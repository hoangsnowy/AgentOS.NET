// The Azure providers as they run in production — our clients over Azure.AI.OpenAI and the OpenAI adapter of
// Microsoft.Extensions.AI — against a local server that answers like Azure. Three packages with their own release cycles have to
// match at run time, and nothing but a real request shows whether they do (see ClaudeSdkTests for what happens when not).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Llm;
using AgentOs.Modules.Llm;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Llm;

public sealed class AzureSdkTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<(string Path, string Key, JsonElement Body)> _seen = new();
    private WebApplication _azure = null!;
    private string _endpoint = string.Empty;
    private string _finish = "stop";

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _azure = builder.Build();
        _azure.MapPost("/openai/deployments/{deployment}/chat/completions", async (string deployment, HttpContext http) =>
        {
            using var body = await JsonDocument.ParseAsync(http.Request.Body);
            _seen.Enqueue((http.Request.Path, http.Request.Headers["api-key"].ToString(), body.RootElement.Clone()));
            return Results.Json(new
            {
                id = "chatcmpl-1",
                @object = "chat.completion",
                created = 1_760_000_000,
                model = deployment,
                choices = new[] { new { index = 0, message = new { role = "assistant", content = "hello from azure" }, finish_reason = _finish } },
                usage = new { prompt_tokens = 420, completion_tokens = 70, total_tokens = 490, prompt_tokens_details = new { cached_tokens = 400 } },
            });
        });
        await _azure.StartAsync();
        _endpoint = _azure.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async ValueTask DisposeAsync() => await _azure.DisposeAsync();

    [Fact]
    public async Task Pool_SendsKeyLimitAndTemperature_AndReadsAnswerAndCachedTokens()
    {
        var response = await Pool().SendAsync(new LlmRequest("Be brief.", "Say hello.", "gpt-4.1", 0.2, 900));

        response.Content.ShouldBe("hello from azure");
        response.InputTokens.ShouldBe(420);
        response.CacheReadTokens.ShouldBe(400);
        response.OutputTokens.ShouldBe(70);
        var (path, key, body) = _seen.ShouldHaveSingleItem();
        path.ShouldBe("/openai/deployments/gpt-4.1/chat/completions");
        key.ShouldBe("azure-key");
        body.GetProperty("temperature").GetDouble().ShouldBe(0.2, 1e-6);
        Limit(body).ShouldBe(900);
        body.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("role").GetString()).ShouldBe(["system", "user"]);
    }

    [Theory]
    [InlineData("length", LlmStop.OutputLimit)]
    [InlineData("content_filter", LlmStop.Refused)]
    public async Task Pool_AnswerBreaksOff_Throws(string finish, LlmStop stop)
    {
        _finish = finish;

        (await Should.ThrowAsync<LlmIncompleteException>(() => Pool().SendAsync(new LlmRequest("s", "u", "gpt-4.1", 0, 900)))).Response.Stop.ShouldBe(stop);
    }

    // The Microsoft Agent Framework provider has a client of its own.
    [Fact]
    public async Task Maf_SendsAndReads()
    {
        var options = new LlmOptions { AzureOpenAi = { Endpoint = _endpoint, ApiKey = "azure-key", Model = "gpt-4.1" } };

        var response = await new MafChatClient(Options.Create(options), new NoOverrides(), NullLogger<MafChatClient>.Instance)
            .SendAsync(new LlmRequest("s", "u", "gpt-4.1", 0.2, 900));

        response.Content.ShouldBe("hello from azure");
        response.CacheReadTokens.ShouldBe(400);
        _seen.ShouldHaveSingleItem().Key.ShouldBe("azure-key");
    }

    private PooledChatLlmClient Pool()
        => new("AzureOpenAI", (key, model) => SdkChatClients.CreateAzure(key, _endpoint, model), _ => ValueTask.FromResult<IReadOnlyList<string>>(["azure-key"]),
            new ApiKeyRouter(TimeProvider.System), SdkChatClients.IsRateLimited, _ => null, NullLogger.Instance, TimeSpan.FromMilliseconds(1), classifyError: SdkChatClients.Classify);

    // Newer SDKs call the limit max_completion_tokens; either way it has to be there.
    private static int Limit(JsonElement body)
        => (body.TryGetProperty("max_completion_tokens", out var limit) ? limit : body.GetProperty("max_tokens")).GetInt32();

    // Nothing set in Settings: the platform's own key and endpoint apply. (IRuntimeOverrides has ValueTask members, so no substitute.)
    private sealed class NoOverrides : IRuntimeOverrides
    {
        public string? ForceProvider { get; set; }

        public string? AnthropicApiKey { get; set; }

        public IReadOnlyList<string> AnthropicApiKeys { get; set; } = [];

        public string? AzureApiKey { get; set; }

        public IReadOnlyList<string> AzureApiKeys { get; set; } = [];

        public string? AzureEndpoint { get; set; }

        public string? GitHubPat { get; set; }

        public string? GitHubRepoOwner { get; set; }

        public string? GitHubRepoName { get; set; }

        public string? GitHubBaseBranch { get; set; }

        public string? GitHubBaseUrl { get; set; }

        public ValueTask<IReadOnlyList<string>> GetAnthropicApiKeysAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<string>>([]);

        public ValueTask<IReadOnlyList<string>> GetAzureApiKeysAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<string>>([]);
    }
}
