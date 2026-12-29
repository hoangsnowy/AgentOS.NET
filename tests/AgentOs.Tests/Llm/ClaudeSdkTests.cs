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
    private readonly List<string> _toolInputs = [];
    private TimeSpan _toolTakes;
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

    // Half a command is a command too: "rm -rf build && git pu…". A call from a turn that broke off is never run, and what the
    // turns before it cost is still counted.
    [Fact]
    public async Task ToolLoop_TurnBreaksOff_ItsToolIsNotRun_AndAllTurnsAreCounted()
    {
        _api.Answer(ToolCall("src", "tool_use", input: 100, output: 60));
        _api.Answer(ToolCall("src && git pu", "max_tokens", input: 200, output: 4_000));

        var error = await Should.ThrowAsync<LlmIncompleteException>(() =>
            PoolWithTool("build_verifier").SendAsync(new LlmRequest("s", "u", "claude-opus-5-6", 0, 4_000, Tools: ["build_verifier"])));

        error.Response.Stop.ShouldBe(LlmStop.OutputLimit);
        error.Response.InputTokens.ShouldBe(300);
        error.Response.OutputTokens.ShouldBe(4_060);
        _api.Bodies.Count.ShouldBe(2);
        _toolInputs.ShouldHaveSingleItem().ShouldNotContain("git pu");
    }

    // A tenant's key goes to Anthropic, alone. The SDK would let the machine it runs on decide otherwise.
    [Fact]
    public async Task MachineWithCredentialsOfItsOwn_ChangesNothing()
    {
        var machine = new Dictionary<string, string>
        {
            ["ANTHROPIC_BASE_URL"] = "http://proxy.example:9999", ["ANTHROPIC_AUTH_TOKEN"] = "someone-else", ["ANTHROPIC_API_KEY"] = "another",
            ["ANTHROPIC_PROFILE"] = "missing", ["ANTHROPIC_CUSTOM_HEADERS"] = "X-Added: yes",
        };
        var before = machine.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (name, value) in machine) { Environment.SetEnvironmentVariable(name, value); }
            _api.Answer(Text("ok", input: 1, output: 1));

            await Pool("tenant-key").SendAsync(Request());
        }
        finally
        {
            foreach (var (name, value) in before) { Environment.SetEnvironmentVariable(name, value); }
        }

        var sent = _api.Requests.ShouldHaveSingleItem();
        sent.Url.ShouldBe("https://api.anthropic.com/v1/messages");
        sent.Headers["x-api-key"].ShouldBe("tenant-key");
        sent.Headers.Keys.ShouldNotContain("Authorization");
        sent.Headers.Keys.ShouldNotContain("X-Added");
        sent.Headers["anthropic-version"].ShouldBe(ClaudeKeyHandler.ApiVersion);
    }

    // The SDK reads ANTHROPIC_CUSTOM_HEADERS once per process, whenever that is, so the handler that takes them out is tested by itself.
    [Fact]
    public async Task ClaudeKeyHandler_LeavesTheSdksHeadersAndOneKey()
    {
        _api.Answer(Text("ok", input: 1, output: 1));
        using var handler = new ClaudeKeyHandler("tenant-key") { InnerHandler = _api };
        using var client = new HttpMessageInvoker(handler, disposeHandler: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages") { Content = new StringContent("{}") };
        request.Headers.Add("x-api-key", ["machine-key", "tenant-key"]);
        request.Headers.Add("Authorization", "Bearer machine");
        request.Headers.Add("X-Added", "yes");
        request.Headers.Add("anthropic-version", "2026-10-21");
        request.Headers.Add("anthropic-beta", "context-1m");
        request.Headers.Add("X-Stainless-Timeout", "900");

        using var _ = await client.SendAsync(request, CancellationToken.None);

        var headers = _api.Requests.ShouldHaveSingleItem().Headers;
        headers["x-api-key"].ShouldBe("tenant-key");
        headers["anthropic-version"].ShouldBe("2023-06-01");
        headers.Keys.Order(StringComparer.OrdinalIgnoreCase).ShouldBe(["anthropic-version", "x-api-key", "X-Stainless-Timeout"], StringComparer.OrdinalIgnoreCase);
    }

    // The deadline is for one turn. A server run builds and tests for an hour in many short ones.
    [Fact]
    public async Task ToolLoop_LongerThanTheDeadline_ButEachTurnShort_Finishes()
    {
        for (var i = 0; i < 5; i++) { _api.Answer(ToolCall("src", "tool_use", input: 1, output: 1)); }
        _api.Answer(Text("done", input: 1, output: 1));
        _toolTakes = TimeSpan.FromMilliseconds(150);

        var response = await PoolWithTool("build_verifier", ["k1", "k2"], TimeSpan.FromMilliseconds(500))
            .SendAsync(new LlmRequest("s", "u", "claude-opus-5-6", 0, 4_000, Tools: ["build_verifier"]));

        response.Content.ShouldEndWith("done");
        _toolInputs.Count.ShouldBe(5);
        _api.Keys.ShouldAllBe(k => k == "k1");
    }

    // The provider fails in the middle of the agent's work. Starting over with the next key, or the next provider, would build,
    // commit and push a second time.
    [Fact]
    public async Task ToolLoop_ProviderFailsAfterAToolRan_NothingIsRepeated()
    {
        _api.Answer(ToolCall("src", "tool_use", input: 1, output: 1));
        _api.Fail((HttpStatusCode)529, "overloaded_error");
        var next = Substitute.For<ILlmClient>();

        var error = await Should.ThrowAsync<LlmException>(() =>
            new FailoverLlmClient([PoolWithTool("build_verifier", ["k1", "k2"]), next], NullLogger<FailoverLlmClient>.Instance)
                .SendAsync(new LlmRequest("s", "u", "claude-opus-5-6", 0, 4_000, Tools: ["build_verifier"])));

        error.ToolsRan.ShouldBeTrue();
        error.Message.ShouldContain("nothing was repeated");
        _api.Keys.ShouldBe(["k1", "k1"]);
        _toolInputs.Count.ShouldBe(1);
        await next.DidNotReceiveWithAnyArgs().SendAsync(default!, default);
    }

    // A time-out that comes as a cancellation, although nobody cancelled. Passed on as it is, the task would wait forever for a run
    // that somebody seems to have stopped.
    [Fact]
    public async Task ToolLoop_TimesOutAfterAToolRan_IsAFailure_NotACancellation()
    {
        _api.Answer(ToolCall("src", "tool_use", input: 1, output: 1));
        _api.Throw(new TaskCanceledException("The request timed out."));

        var error = await Should.ThrowAsync<LlmException>(() => PoolWithTool("build_verifier", ["k1", "k2"])
            .SendAsync(new LlmRequest("s", "u", "claude-opus-5-6", 0, 4_000, Tools: ["build_verifier"])));

        error.ToolsRan.ShouldBeTrue();
        _api.Keys.ShouldBe(["k1", "k1"]);
    }

    // How this provider broke unnoticed. The next one in the chain, or the offline demo, must not answer in its place.
    [Fact]
    public async Task BugOfOurs_IsShown_NotCoveredUpByAnotherProvider()
    {
        _api.Throw(new MissingMethodException("Method not found."));
        var next = Substitute.For<ILlmClient>();

        var error = await Should.ThrowAsync<LlmException>(() =>
            new FailoverLlmClient([Pool("k1", "k2"), next], NullLogger<FailoverLlmClient>.Instance).SendAsync(Request()));

        error.Unexpected.ShouldBeTrue();
        error.Message.ShouldContain("Method not found.");
        await next.DidNotReceiveWithAnyArgs().SendAsync(default!, default);
    }

    // Left alone, the SDK gives 1,500 tokens 45 seconds; a model that thinks needs more, and a cut-off call is asked again.
    [Fact]
    public async Task SlowAnswer_GetsTheSameTimeWhateverItsLimit()
    {
        _api.Answer(Text("ok", input: 1, output: 1));

        await Pool().SendAsync(new LlmRequest("s", "u", "claude-haiku-4-5", 0.1, 1_500));

        _api.Requests.ShouldHaveSingleItem().Headers["X-Stainless-Timeout"].ShouldBe("960");
    }

    // The next key is asked instead: the SDK's own retries would first wait on a key that is known to be busy or wrong.
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limit_error")]
    [InlineData((HttpStatusCode)529, "overloaded_error")]
    [InlineData(HttpStatusCode.InternalServerError, "api_error")]
    [InlineData(HttpStatusCode.Unauthorized, "authentication_error")]
    [InlineData(HttpStatusCode.PaymentRequired, "billing_error")]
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

    // The answer has begun and never ends: the connection breaks in the middle, or nothing more comes.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnswerStartsAndNeverEnds_TheNextKeyAnswers(bool breaks)
    {
        _api.Unfinished(breaks);
        _api.Answer(Text("ok", input: 1, output: 1));

        (await PoolWithTool(null, ["k1", "k2"], TimeSpan.FromMilliseconds(300)).SendAsync(Request())).Content.ShouldBe("ok");

        _api.Keys.ShouldBe(["k1", "k2"]);
    }

    // The request itself is wrong: every key, and every other provider, would get the same. The agents know LlmException, and the
    // person has to read why.
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "invalid_request_error", "prompt is too long: 214290 tokens > 200000 maximum")]
    [InlineData(HttpStatusCode.NotFound, "not_found_error", "model: claude-opus-9")]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "request_too_large", "Request exceeds the maximum size")]
    public async Task RejectedRequest_IsNotRepeated_AndSaysWhy(HttpStatusCode status, string type, string message)
    {
        _api.Fail(status, type, message);
        var next = Substitute.For<ILlmClient>();

        var error = await Should.ThrowAsync<LlmException>(() =>
            new FailoverLlmClient([Pool("k1", "k2"), next], NullLogger<FailoverLlmClient>.Instance).SendAsync(Request()));

        error.StatusCode.ShouldBe((int)status);
        error.Message.ShouldContain(message);
        SdkChatClients.IsRateLimited(error).ShouldBeFalse();   // "214290" holds a 429
        _api.Keys.ShouldBe(["k1"]);
        await next.DidNotReceiveWithAnyArgs().SendAsync(default!, default);
    }

    private static LlmRequest Request() => new("s", "u", "claude-sonnet-5-6", 0, 1_000);

    private PooledChatLlmClient Pool(params string[] keys) => PoolWithTool(null, keys);

    private PooledChatLlmClient PoolWithTool(string? tool, string[]? keys = null, TimeSpan? deadline = null)
    {
        var registry = new InMemoryToolRegistry();
        if (tool is not null)
        {
            var builds = Substitute.For<ITool>();
            builds.Definition.Returns(new ToolDefinition(tool, "Builds the code.", """{"type":"object","properties":{"path":{"type":"string"}}}"""));
            builds.InvokeAsync(Arg.Any<ToolInvocationRequest>(), Arg.Any<CancellationToken>())
                .Returns(async ci =>
                {
                    await Task.Delay(_toolTakes);
                    _toolInputs.Add(ci.Arg<ToolInvocationRequest>().Input.ToString()!);
                    return ToolInvocationResult.Success(ci.Arg<ToolInvocationRequest>().CallId, "Build succeeded");
                });
            registry.Register(builds);
        }
        return new("Claude", (key, _) => SdkChatClients.CreateClaude(key, _http), _ => ValueTask.FromResult<IReadOnlyList<string>>(keys is { Length: > 0 } ? keys : ["k1"]),
            new ApiKeyRouter(TimeProvider.System), SdkChatClients.IsRateLimited, _ => null, NullLogger.Instance, TimeSpan.FromMilliseconds(1),
            toolRegistry: registry, classifyError: SdkChatClients.Classify, answerDeadline: deadline);
    }

    private static string ToolCall(string path, string stop, int input, int output) => $$"""
        {"id":"msg_3","type":"message","role":"assistant","model":"claude-opus-5-6","stop_reason":"{{stop}}","stop_sequence":null,
         "content":[{"type":"tool_use","id":"toolu_1","name":"build_verifier","input":{"path":"{{path}}" } }],
         "usage":{"input_tokens":{{input}},"output_tokens":{{output}} } }
        """;

    private static string Text(string text, int input, int output, int cacheRead = 0) => $$"""
        {"id":"msg_2","type":"message","role":"assistant","model":"claude-opus-5-6","stop_reason":"end_turn","stop_sequence":null,
         "content":[{"type":"text","text":"{{text}}"}],
         "usage":{"input_tokens":{{input}},"cache_read_input_tokens":{{cacheRead}},"cache_creation_input_tokens":0,"output_tokens":{{output}} } }
        """;

    // Answers in order, and keeps what was asked.
    private sealed class MessagesApi : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage?> _answers = new();
        private readonly Queue<Exception> _throws = new();
        private readonly List<HttpResponseMessage> _owned = [];

        public List<JsonElement> Bodies { get; } = [];

        public List<string> Keys { get; } = [];

        public List<(string Url, Dictionary<string, string> Headers)> Requests { get; } = [];

        public void Answer(string json) => Add(HttpStatusCode.OK, json);

        public void Fail(HttpStatusCode status, string type, string message = "no")
            => Add(status, $$"""{"type":"error","error":{"type":"{{type}}","message":"{{message}}"},"request_id":"req_1"}""");

        public void Break() => Throw(new HttpRequestException(HttpRequestError.ResponseEnded, "The connection broke."));

        public void Throw(Exception ex)
        {
            _answers.Enqueue(null);
            _throws.Enqueue(ex);
        }

        // 200 and the first half of a message, then an error or silence.
        public void Unfinished(bool breaks)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HalfAMessage(breaks)) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            _owned.Add(response);
            _answers.Enqueue(response);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Keys.Add(request.Headers.GetValues("x-api-key").Single());
            Requests.Add((request.RequestUri!.ToString(), request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase)));
            Bodies.Add(JsonElement.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)));
            return _answers.Dequeue() ?? throw _throws.Dequeue();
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

    private sealed class HalfAMessage(bool breaks) : System.IO.Stream
    {
        private bool _begun;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_begun)
            {
                _begun = true;
                return Encoding.UTF8.GetBytes("""{"id":"msg_1","type":"mess""", buffer.Span);
            }
            if (breaks) { throw new System.IO.IOException("The response ended prematurely."); }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }
    }
}
