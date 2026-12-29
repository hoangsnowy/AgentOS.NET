// The Claude provider as it runs in production — our pool, Microsoft.Extensions.AI's tool loop and Anthropic's own SDK — against the
// HTTP answers of the Messages API. Only the network is replaced. These are the things a change of SDK or of its version can break
// without a compile error.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Llm;
using AgentOs.Domain.Tools;
using AgentOs.Modules.Llm;
using AgentOs.Modules.Tools.Registry;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Llm;

public sealed class ClaudeSdkTests : IDisposable
{
    private readonly MessagesApi _api = new();
    private readonly HttpClient _http;

    public ClaudeSdkTests() => _http = new HttpClient(_api);

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }

    [Fact]
    public async Task Request_CarriesKeyPromptLimitAndImage_AndNoTemperatureForAModelThatRefusesIt()
    {
        _api.Answer(Text("Hello.", input: 40, output: 5));

        var response = await Pool().SendAsync(new LlmRequest("You are brief.", "Say hello.", "claude-opus-5-6", 0.3, 9_000)
        {
            Images = [new LlmImage("a.png", [1, 2, 3], "image/png")],
        });

        response.Content.ShouldBe("Hello.");
        response.Model.ShouldBe("claude-opus-5-6");
        response.InputTokens.ShouldBe(40);
        _api.Keys.ShouldBe(["k1"]);
        var sent = _api.Bodies.ShouldHaveSingleItem();
        sent.GetProperty("model").GetString().ShouldBe("claude-opus-5-6");
        sent.GetProperty("max_tokens").GetInt32().ShouldBe(9_000);
        sent.GetProperty("system").ToString().ShouldContain("You are brief.");
        sent.TryGetProperty("temperature", out _).ShouldBeFalse();
        var content = sent.GetProperty("messages")[0].GetProperty("content").EnumerateArray().ToList();
        content.Select(c => c.GetProperty("type").GetString()).ShouldBe(["text", "image"]);
        content[1].GetProperty("source").GetProperty("data").GetString().ShouldBe(Convert.ToBase64String([1, 2, 3]));
    }

    // QA scores at 0.1 to be steady. An SDK that drops the setting changes the agents without an error anywhere.
    [Fact]
    public async Task Request_ModelThatTakesATemperature_GetsTheAgents()
    {
        _api.Answer(Text("ok", input: 1, output: 1));

        await Pool().SendAsync(new LlmRequest("s", "u", "claude-haiku-4-5", 0.1, 1_500));

        _api.Bodies.ShouldHaveSingleItem().GetProperty("temperature").GetDouble().ShouldBe(0.1, 1e-6);
    }

    // The newest models refuse a conversation (400) in which an earlier turn was changed, so what Claude thought before it called
    // the tool has to go back exactly as it came, signature included.
    [Fact]
    public async Task ToolLoop_RunsTheTool_SendsThinkingBackUnchanged_AndAddsUpTheTurns()
    {
        _api.Answer("""
            {"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-6","stop_reason":"tool_use","stop_sequence":null,
             "content":[{"type":"thinking","thinking":"I should build it.","signature":"c2lnbmF0dXJl"},
                        {"type":"text","text":"Building."},
                        {"type":"tool_use","id":"toolu_1","name":"build_verifier","input":{"path":"src"}}],
             "usage":{"input_tokens":100,"cache_creation_input_tokens":900,"cache_read_input_tokens":0,"output_tokens":60,"output_tokens_details":{"thinking_tokens":30}}}
            """);
        _api.Answer(Text("It builds.", input: 50, output: 10, cacheRead: 1_000));

        var response = await PoolWithTool("build_verifier").SendAsync(new LlmRequest("s", "Does it build?", "claude-opus-5-6", 0, 4_000, Tools: ["build_verifier"]));

        response.Content.ShouldEndWith("It builds.");
        response.Stop.ShouldBe(LlmStop.Completed);
        response.InputTokens.ShouldBe(2_050);
        response.CacheReadTokens.ShouldBe(1_000);
        response.CacheWriteTokens.ShouldBe(900);
        response.OutputTokens.ShouldBe(70);
        response.ReasoningTokens.ShouldBe(30);
        _api.Bodies.Count.ShouldBe(2);
        _api.Bodies[0].GetProperty("tools")[0].GetProperty("name").GetString().ShouldBe("build_verifier");
        var turns = _api.Bodies[1].GetProperty("messages").EnumerateArray().ToList();
        var thought = turns[1].GetProperty("content")[0];
        thought.GetProperty("type").GetString().ShouldBe("thinking");
        thought.GetProperty("thinking").GetString().ShouldBe("I should build it.");
        thought.GetProperty("signature").GetString().ShouldBe("c2lnbmF0dXJl");
        var result = turns[2].GetProperty("content")[0];
        result.GetProperty("type").GetString().ShouldBe("tool_result");
        result.GetProperty("tool_use_id").GetString().ShouldBe("toolu_1");
        result.ToString().ShouldContain("Build succeeded");
    }

    // The next key is asked at once: the SDK's own retries would first wait on a key that is known to be busy or wrong.
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limit_error")]
    [InlineData((HttpStatusCode)529, "overloaded_error")]
    [InlineData(HttpStatusCode.InternalServerError, "api_error")]
    [InlineData(HttpStatusCode.Unauthorized, "authentication_error")]
    public async Task ErrorOfOneKey_TheNextKeyAnswers(HttpStatusCode status, string type)
    {
        _api.Fail(status, type);
        _api.Answer(Text("From the second key.", input: 1, output: 1));

        (await Pool("k1", "k2").SendAsync(Request())).Content.ShouldBe("From the second key.");

        _api.Keys.ShouldBe(["k1", "k2"]);
    }

    [Fact]
    public async Task ConnectionBreaks_TheNextKeyAnswers()
    {
        _api.Break();
        _api.Answer(Text("ok", input: 1, output: 1));

        (await Pool("k1", "k2").SendAsync(Request())).Content.ShouldBe("ok");
    }

    // The request itself is wrong: every key would say so, and the person has to read why.
    [Fact]
    public async Task BadRequest_IsNotRepeated_AndSaysWhy()
    {
        _api.Fail(HttpStatusCode.BadRequest, "invalid_request_error", "max_tokens: 999999 > 128000");

        var error = await Should.ThrowAsync<Exception>(() => Pool("k1", "k2").SendAsync(Request()));

        SdkChatClients.Classify(error).ShouldBe(LlmErrorKind.BadRequest);
        error.Message.ShouldContain("max_tokens: 999999 > 128000");
        _api.Keys.ShouldBe(["k1"]);
    }

    private static LlmRequest Request() => new("s", "u", "claude-sonnet-5-6", 0, 1_000);

    private PooledChatLlmClient Pool(params string[] keys) => PoolWithTool(null, keys);

    private PooledChatLlmClient PoolWithTool(string? tool, params string[] keys)
    {
        var registry = new InMemoryToolRegistry();
        if (tool is not null)
        {
            var builds = Substitute.For<ITool>();
            builds.Definition.Returns(new ToolDefinition(tool, "Builds the code.", """{"type":"object","properties":{"path":{"type":"string"}}}"""));
            builds.InvokeAsync(Arg.Any<ToolInvocationRequest>(), Arg.Any<CancellationToken>())
                .Returns(ci => ToolInvocationResult.Success(ci.Arg<ToolInvocationRequest>().CallId, "Build succeeded"));
            registry.Register(builds);
        }
        return new("Claude", (key, _) => SdkChatClients.CreateClaude(key, _http), _ => ValueTask.FromResult<IReadOnlyList<string>>(keys.Length == 0 ? ["k1"] : keys),
            new ApiKeyRouter(TimeProvider.System), SdkChatClients.IsRateLimited, _ => null, NullLogger.Instance, TimeSpan.FromMilliseconds(1),
            toolRegistry: registry, classifyError: SdkChatClients.Classify);
    }

    private static string Text(string text, int input, int output, int cacheRead = 0) => $$"""
        {"id":"msg_2","type":"message","role":"assistant","model":"claude-opus-5-6","stop_reason":"end_turn","stop_sequence":null,
         "content":[{"type":"text","text":"{{text}}"}],
         "usage":{"input_tokens":{{input}},"cache_read_input_tokens":{{cacheRead}},"cache_creation_input_tokens":0,"output_tokens":{{output}} } }
        """;

    // Answers in order, and keeps what was asked.
    private sealed class MessagesApi : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage?> _answers = new();
        private readonly List<HttpResponseMessage> _owned = [];

        public List<JsonElement> Bodies { get; } = [];

        public List<string> Keys { get; } = [];

        public void Answer(string json) => Add(HttpStatusCode.OK, json);

        public void Fail(HttpStatusCode status, string type, string message = "no")
            => Add(status, $$"""{"type":"error","error":{"type":"{{type}}","message":"{{message}}"},"request_id":"req_1"}""");

        public void Break() => _answers.Enqueue(null);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Keys.Add(request.Headers.GetValues("x-api-key").Single());
            Bodies.Add(JsonElement.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)));
            return _answers.Dequeue() ?? throw new HttpRequestException(HttpRequestError.ResponseEnded, "The connection broke.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _owned.ForEach(r => r.Dispose()); }
            base.Dispose(disposing);
        }

        private void Add(HttpStatusCode status, string json)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            _owned.Add(response);
            _answers.Enqueue(response);
        }
    }
}
