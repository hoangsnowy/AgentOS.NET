// The HTTP client defaults of both hosts: a transient failure is retried, but never a request that creates something (SendOnce).

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Modules.Tenants.Keycloak;
using AgentOs.ServiceDefaults;
using AgentOs.SharedKernel.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.ServiceDefaults;

public sealed class HttpClientDefaultsTests
{
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task ServiceDefaults_TransientFailure_RetriesEverythingButSendOnce(bool sendOnce, int expectedCalls)
    {
        using var server = new FailsOnce();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.AddServiceDefaults();
        builder.Services.AddHttpClient("t").ConfigurePrimaryHttpMessageHandler(() => server);
        using var host = builder.Build();
        using var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("t");
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://service.test/things");
        if (sendOnce) { request.SendOnce(); }

        using var response = await client.SendAsync(request);

        server.Calls.ShouldBe(expectedCalls);
        response.StatusCode.ShouldBe(sendOnce ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
    }

    // The one caller that must not be repeated, behind the real defaults: a second "create user" would be answered with 409, and
    // the account that the first one had made would count as "taken".
    [Fact]
    public async Task KeycloakAdminClient_CreateFails_IsSentOnce()
    {
        using var keycloak = new CountsCreates();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.AddServiceDefaults();
        builder.Services.Configure<KeycloakAdminOptions>(o => o.BaseUrl = "http://keycloak.test");
        builder.Services.AddHttpClient<IKeycloakAdminClient, KeycloakAdminClient>().ConfigurePrimaryHttpMessageHandler(() => keycloak);
        using var host = builder.Build();

        await Should.ThrowAsync<KeycloakAdminException>(() => host.Services.GetRequiredService<IKeycloakAdminClient>()
            .CreateUserAsync("bob", "bob@acme.test", "acme", ["member"], sendVerifyEmail: false, "Sup3rSecure!Pass"));

        keycloak.Creates.ShouldBe(1);
    }

    private sealed class CountsCreates : HttpMessageHandler
    {
        private readonly List<HttpResponseMessage> _owned = [];

        public int Creates { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isToken = request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal);
            var isCreate = request.Method == HttpMethod.Post && !isToken;
            if (isCreate) { Creates++; }
            var response = new HttpResponseMessage(isCreate ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = new StringContent(isToken ? """{"access_token":"tok","expires_in":300}""" : "[]", System.Text.Encoding.UTF8, "application/json"),
            };
            _owned.Add(response);
            return Task.FromResult(response);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _owned.ForEach(r => r.Dispose()); }
            base.Dispose(disposing);
        }
    }

    private sealed class FailsOnce : HttpMessageHandler
    {
        private readonly HttpResponseMessage _down = new(HttpStatusCode.ServiceUnavailable);
        private readonly HttpResponseMessage _ok = new(HttpStatusCode.OK);
        private int _calls;

        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Interlocked.Increment(ref _calls) == 1 ? _down : _ok);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _down.Dispose();
                _ok.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
