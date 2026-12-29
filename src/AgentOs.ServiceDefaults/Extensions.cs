// Aspire service defaults: OpenTelemetry, health checks, service discovery, HTTP resilience.
// Shared by AgentOs.Api and AgentOs.Web; wired by the AppHost.
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using AgentOs.SharedKernel.Hosting;
using AgentOs.SharedKernel.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Polly;

namespace AgentOs.ServiceDefaults;

/// <summary>Aspire-compatible defaults shared by the API + Web hosts.</summary>
public static class Extensions
{
    /// <summary>Adds OpenTelemetry, default health checks, service discovery, HTTP client resilience,
    /// and forwarded-headers handling (for TLS-terminating reverse proxies / Container Apps ingress).</summary>
    public static IHostApplicationBuilder AddServiceDefaults(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.AddAgentOsLogging();
        builder.ConfigureOpenTelemetry();
        builder.AddDefaultHealthChecks();

        builder.Services.AddServiceDiscovery();

        // Behind Azure Container Apps (and any TLS-terminating ingress) the app receives plain HTTP with
        // X-Forwarded-Proto: https. Without honouring it the OIDC middleware builds an http:// redirect_uri
        // (Keycloak then rejects it) and CookieSecurePolicy.Always drops the auth cookie. GAP-05: the headers are
        // honoured only from loopback + the ingress ranges the deployment lists (Hosting:TrustedProxies /
        // Hosting:TrustedNetworks) — never from any peer. PostConfigure, so ASPNETCORE_FORWARDEDHEADERS_ENABLED's own
        // setup (which clears the lists) cannot widen it. Parsed now so a bad entry fails the boot, not a request.
        HostingSecurity.ConfigureForwardedHeaders(new ForwardedHeadersOptions(), builder.Configuration);
        builder.Services.PostConfigure<ForwardedHeadersOptions>(options =>
            HostingSecurity.ConfigureForwardedHeaders(options, builder.Configuration));

        // GAP-05: links (invitations, pairing, hub URLs) come from Hosting:PublicBaseUrl — required outside Development.
        var origin = PublicOrigin.FromConfiguration(builder.Configuration, builder.Environment);
        builder.Services.AddSingleton(origin);
        // Host filtering is ours (UseAgentOsForwardedHeaders), so probes can be exempt; the framework's filter — which
        // reads the same AllowedHosts key and would 400 a probe sent to the pod IP — is neutralised.
        builder.Services.PostConfigure<Microsoft.AspNetCore.HostFiltering.HostFilteringOptions>(o => o.AllowedHosts = ["*"]);

        // `localhost` shares ONE cookie jar across every dev app on the box, so the Cookie header to a
        // dev host can blow past Kestrel's 32 KB default → HTTP 431 (Request Header Fields Too Large)
        // before the request even reaches auth. 128 KB still wasn't enough on a heavily-used dev box
        // (many localhost apps piling cookies into the one jar), so this is 512 KB — kept in lockstep
        // with Keycloak's QUARKUS_HTTP_LIMITS_MAX_HEADER_SIZE in the AppHost so the whole OIDC round-trip
        // survives without clearing cookies or using an incognito window. Cloud requests carry no such
        // bloat, so the larger ceiling is harmless there.
        builder.Services.Configure<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>(o =>
            o.Limits.MaxRequestHeadersTotalSize = 512 * 1024);

        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            http.AddStandardResilienceHandler(o =>
            {
                // A request that must not be repeated (it creates something) says so: OutgoingRequests.SendOnce.
                var transient = o.Retry.ShouldHandle;
                o.Retry.ShouldHandle = args => args.Context.GetRequestMessage().IsSendOnce() ? ValueTask.FromResult(false) : transient(args);
            });
            http.AddServiceDiscovery();
        });

        return builder;
    }

    /// <summary>The FIRST middleware: rejects a Host that is not allowed (GAP-05 — see <see cref="HostingSecurity"/>),
    /// then applies forwarded headers from trusted proxies so every downstream component (OIDC, cookie policy, rate
    /// limits, audit) sees the original https scheme + client IP. Call before any auth.</summary>
    public static WebApplication UseAgentOsForwardedHeaders(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (HostingSecurity.AllowedHosts(app.Configuration, app.Services.GetRequiredService<PublicOrigin>()) is { } hosts)
        {
            app.Use(HostingSecurity.HostFilter(hosts));
        }
        app.UseForwardedHeaders();
        return app;
    }

    /// <summary>Configures OpenTelemetry logging, metrics, and tracing (+ OTLP export when configured).</summary>
    public static IHostApplicationBuilder ConfigureOpenTelemetry(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
            // Mask credential-shaped substrings on every exported record (OTLP/App Insights).
            logging.AddProcessor(new SecretMaskingLogProcessor());
        });

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddMeter("AgentOs.Llm") // SharedKernel.Telemetry.LlmTelemetry.SourceName — kept literal to avoid coupling this Aspire-shared project.
                .AddMeter("AgentOs.Tools") // evidence health (inline writes, lost rows, runner-reported refusals) + tool-output savings (ToolTelemetry.MeterName)
                .AddMeter("AgentOs.Pipeline") // runs by outcome, run duration, budget refusals + utilization (PipelineTelemetry.MeterName)
                .AddMeter(HealthMetricsPublisher.MeterName) // health check status per check (agentos.health.status)
                .AddMeter("AgentOs.Persistence") // RLS connections by scope + platform scopes by reason (RowLevelSecurity.MeterName)
                .AddMeter("AgentOs.Audit") // audit rows not recorded, by reason (Modules.Tenants AuditTelemetry.MeterName)
                .AddMeter(RequestRateLimitPolicy.MeterName) // 429s from the global request limiter (agentos.http.rate_limited)
                .AddMeter("Npgsql")) // connection pool + command duration (db.client.*) — the Postgres side of the run SLOs
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddSource("AgentOs.Llm"));

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        return builder;
    }

    /// <summary>Adds a "self" liveness check plus real readiness probes: Postgres when
    /// <c>ConnectionStrings:DefaultConnection</c> is configured, and the OIDC discovery document when
    /// <c>Auth:Keycloak:Authority</c> is set outside Development (dev/standalone runs must stay healthy
    /// with no external services — the Aspire dashboard already covers dependency health in dev).</summary>
    public static IHostApplicationBuilder AddDefaultHealthChecks(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var checks = builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);
        // E1.10: every check's status is also a metric (agentos.health.status). The publisher RUNS every check (the
        // Postgres ping, the Keycloak discovery fetch) on its own schedule, per replica — once a minute is plenty for
        // alerts that wait minutes, and keeps the IdP from being polled by the metric on top of the /health probes.
        builder.Services.AddSingleton<IHealthCheckPublisher, HealthMetricsPublisher>();
        builder.Services.Configure<HealthCheckPublisherOptions>(o =>
        {
            o.Delay = HealthMetricsPublisher.FirstPublishDelay;
            o.Period = HealthMetricsPublisher.PublishPeriod;
        });

        var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            checks.Add(new HealthCheckRegistration(
                "postgres",
                _ => new PostgresHealthCheck(connectionString),
                HealthStatus.Unhealthy,
                tags: ["ready"],
                timeout: TimeSpan.FromSeconds(5)));
            // GAP-14: whether the database wall is up. Degraded (still 200) when an operator turned it off on purpose, so
            // the readiness probe passes but agentos.health.status and the /health body say so.
            checks.AddCheck<RowLevelSecurityHealthCheck>("row-level-security", HealthStatus.Unhealthy, tags: ["ready"]);
        }

        // Probe the discovery document over the backend-reachable URL: behind ACA the public
        // authority is not hairpin-reachable from inside the environment, so an explicit
        // MetadataAddress (internal http) wins over the public Authority when configured.
        var metadataAddress = builder.Configuration["Auth:Keycloak:MetadataAddress"];
        var authority = builder.Configuration["Auth:Keycloak:Authority"];
        var probeUrl = !string.IsNullOrWhiteSpace(metadataAddress)
            ? metadataAddress
            : string.IsNullOrWhiteSpace(authority) ? null : authority.TrimEnd('/') + "/.well-known/openid-configuration";
        if (!builder.Environment.IsDevelopment()
            && !string.IsNullOrWhiteSpace(probeUrl)
            && Uri.TryCreate(probeUrl, UriKind.Absolute, out var metadataUri))
        {
            builder.Services.AddHttpClient(OidcMetadataHealthCheck.ClientName);
            checks.Add(new HealthCheckRegistration(
                "keycloak",
                sp => new OidcMetadataHealthCheck(sp.GetRequiredService<IHttpClientFactory>(), metadataUri),
                HealthStatus.Unhealthy,
                tags: ["ready"],
                timeout: TimeSpan.FromSeconds(10)));
        }

        return builder;
    }

    /// <summary>Maps /health (readiness — all checks) and /alive (liveness — live-tagged checks),
    /// both with a JSON body naming each check and its status. Mapped UNCONDITIONALLY: Container Apps /
    /// k8s liveness+readiness probes must work in Production, not just Development.</summary>
    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Probes carry no credentials and must never be throttled (GAP-13 fallback policy / GAP-02 limiter).
        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            ResponseWriter = HealthJsonWriter.WriteAsync,
        }).AllowAnonymous().DisableRateLimiting();
        app.MapHealthChecks("/alive", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains("live"),
            ResponseWriter = HealthJsonWriter.WriteAsync,
        }).AllowAnonymous().DisableRateLimiting();

        return app;
    }
}
