// The HTTP client defaults of both hosts: a transient failure is retried, but never a request that creates something (SendOnce).

using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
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

    private sealed class FailsOnce : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(Interlocked.Increment(ref _calls) == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));
    }
}
