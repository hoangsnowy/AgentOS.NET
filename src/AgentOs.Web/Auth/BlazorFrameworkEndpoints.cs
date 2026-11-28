// GAP-13 — the Web's fallback authorization policy (RequireAuthenticatedUser) also reaches the endpoints Blazor maps
// for its circuits under /_blazor. The sign-in and sign-up pages are interactive Server components, so an anonymous
// visitor must be able to negotiate and open a circuit; the PAGES stay protected by their own [Authorize] /
// [AllowAnonymous] (endpoint metadata for the document request, AuthorizeRouteView inside the circuit).
//
// GAP-02 — the circuit's housekeeping calls (/_blazor/initializers on every page load, /_blazor/disconnect as the page
// unloads) are not counted by the global request limiter. Opening a circuit (/_blazor/negotiate) and the document still
// are, which is what bounds a flood of new circuits. Measured: the UI E2E suite sends ~370 counted requests a minute as one
// user, ~180 of them housekeeping; with those counted, the 240/min per-user bucket ran to 27 tokens locally and dry on CI.
//
// .NET 11 adds two framework endpoints to the same data source: /_blazor/refresh (the SignalR auth-refresh call a
// long-lived circuit makes to swap in a renewed principal — public like /negotiate, the hub authenticates the
// caller itself) and, in Development, /_framework/dotnet-browser-tools/hot-reload-settings.json (the browser tools'
// static settings document). Framework FILES under /_framework (a last segment with an extension) are static assets:
// public and not rate-limited. Other /_framework routes (e.g. /_framework/opaque-redirect) keep the fallback policy.

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;

namespace AgentOs.Web.Auth;

/// <summary>Endpoint conventions for Blazor's own circuit endpoints (and nothing else).</summary>
internal static class BlazorFrameworkEndpoints
{
    /// <summary>The path Blazor Server maps its hub and helpers under.</summary>
    internal const string Prefix = "/_blazor";

    /// <summary>True for <c>/_blazor</c> and anything below it (not for a page route that merely starts with the text).</summary>
    internal static bool IsCircuitEndpoint(EndpointBuilder builder) =>
        builder is RouteEndpointBuilder { RoutePattern.RawText: { } raw }
        && (raw.Equals(Prefix, System.StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith(Prefix + "/", System.StringComparison.OrdinalIgnoreCase));

    /// <summary>The path the framework serves its own files under (e.g. the Development browser-tools settings).</summary>
    internal const string FrameworkPrefix = "/_framework/";

    /// <summary>True for a framework file under <c>/_framework/</c> (last segment has an extension) — a static asset,
    /// not an app route such as <c>/_framework/opaque-redirect</c>.</summary>
    internal static bool IsFrameworkFile(EndpointBuilder builder) =>
        builder is RouteEndpointBuilder { RoutePattern.RawText: { } raw }
        && raw.StartsWith(FrameworkPrefix, System.StringComparison.OrdinalIgnoreCase)
        && raw.AsSpan(raw.LastIndexOf('/') + 1).Contains('.');

    /// <summary>True for the circuit's housekeeping calls the limiter doesn't count (<c>/initializers</c>, <c>/disconnect</c>).</summary>
    internal static bool IsHousekeeping(EndpointBuilder builder) =>
        builder is RouteEndpointBuilder { RoutePattern.RawText: { } raw }
        && (raw.StartsWith(Prefix + "/initializers", System.StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith(Prefix + "/disconnect", System.StringComparison.OrdinalIgnoreCase));

    /// <summary>The convention: circuit endpoints are <see cref="AllowAnonymousAttribute"/>; the housekeeping ones are also
    /// <see cref="DisableRateLimitingAttribute"/>. Pages are left alone.</summary>
    internal static void Apply(EndpointBuilder builder)
    {
        if (IsCircuitEndpoint(builder))
        {
            builder.Metadata.Add(new AllowAnonymousAttribute());
        }
        if (IsHousekeeping(builder))
        {
            builder.Metadata.Add(new DisableRateLimitingAttribute());
        }
        if (IsFrameworkFile(builder))
        {
            builder.Metadata.Add(new AllowAnonymousAttribute());
            builder.Metadata.Add(new DisableRateLimitingAttribute());
        }
    }
}
