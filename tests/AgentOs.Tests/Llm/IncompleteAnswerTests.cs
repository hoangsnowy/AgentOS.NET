// An answer that breaks off, or a refusal, must never reach an agent as if it were a result. Until 2026-12-30 the gateway did not
// look at why a model stopped: half a JSON went on, and the person read "response is not parseable JSON" instead of "raise the
// limit". The Claude cases run through Anthropic's real SDK, against the HTTP answer the API gives. That also
// guards the provider itself: for weeks every call with a Claude key failed (MissingMethodException), because an older SDK no longer
// matched the Microsoft.Extensions.AI we ship, and no test ever sent one.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Llm;
using AgentOs.Modules.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Llm;

public sealed class IncompleteAnswerTests
{
    [Theory]
    [InlineData("max_tokens", LlmStop.OutputLimit, "reached the limit of 4,000 output tokens")]
    [InlineData("model_context_window_exceeded", LlmStop.ContextLimit, "don't fit into claude-opus-5-6's context")]
    [InlineData("refusal", LlmStop.Refused, "declined to answer")]
    [InlineData("schema_enforcement_failed", LlmStop.SchemaNotMet, "in the form that was asked for")]
    public async Task Claude_StoppedForAReason_ThrowsInPlainWords_WithWhatItCost(string reason, LlmStop stop, string says)
    {
        using var http = new HttpClient(new ClaudeSays(reason, """{"title":"Half an ans"""));

        var error = await Should.ThrowAsync<LlmIncompleteException>(() => Pool(Claude(http)).SendAsync(Request()));

        error.Message.ShouldContain(says);
        error.Provider.ShouldBe("Claude");
        error.Response.Stop.ShouldBe(stop);
        error.Response.InputTokens.ShouldBe(1_200);
        error.Response.OutputTokens.ShouldBe(4_000);
        error.Response.CostUsd.ShouldBeGreaterThan(0m);
    }

    [Theory]
    [InlineData("end_turn")]
    [InlineData("stop_sequence")]
    public async Task Claude_FinishedNormally_IsReturned(string reason)
    {
        using var http = new HttpClient(new ClaudeSays(reason, "All done."));

        var response = await Pool(Claude(http)).SendAsync(Request());

        response.Content.ShouldBe("All done.");
        response.Stop.ShouldBe(LlmStop.Completed);
    }

    // The connection test allows five tokens, so a thinking model always stops at the limit. That is a sign of life.
    [Fact]
    public async Task Probe_StoppedAtItsLimit_IsAnAnswer()
    {
        using var http = new HttpClient(new ClaudeSays("max_tokens", ""));

        (await Pool(Claude(http)).SendAsync(LlmProbe.Request("Claude", null))).Stop.ShouldBe(LlmStop.OutputLimit);
    }

    public static TheoryData<string, LlmStop> OtherProviders => new() { { "length", LlmStop.OutputLimit }, { "content_filter", LlmStop.Refused } };

    [Theory]
    [MemberData(nameof(OtherProviders))]
    public async Task AnyProvider_LengthOrContentFilter_Throws(string finish, LlmStop stop)
    {
        var chat = Chat(new ChatFinishReason(finish), reasoning: 3_100);

        (await Should.ThrowAsync<LlmIncompleteException>(() => Pool(chat).SendAsync(Request()))).Response.Stop.ShouldBe(stop);
        (await Should.ThrowAsync<LlmIncompleteException>(() => new ChatClientLlmClient(chat, "OpenAI").SendAsync(Request()))).Response.Stop.ShouldBe(stop);
    }

    // Thinking counts toward the limit, and most people don't expect that.
    [Fact]
    public async Task OutputLimit_SaysHowMuchWentIntoThinking_AndWhatToDo()
    {
        var error = await Should.ThrowAsync<LlmIncompleteException>(() => Pool(Chat(ChatFinishReason.Length, reasoning: 3_100)).SendAsync(Request()));

        error.Message.ShouldContain("3,100 of them went into thinking");
        error.Message.ShouldContain("Settings › Agent profiles");
    }

    // Neither another key nor another provider: the first would give the same half answer, the second hides the problem.
    [Fact]
    public async Task IncompleteAnswer_IsNotAnOutage_NoOtherKeyOrProviderIsAsked()
    {
        var chat = Chat(ChatFinishReason.Length);
        var next = Substitute.For<ILlmClient>();

        await Should.ThrowAsync<LlmIncompleteException>(() =>
            new FailoverLlmClient([Pool(chat, "k1", "k2"), next], NullLogger<FailoverLlmClient>.Instance).SendAsync(Request()));

        await chat.ReceivedWithAnyArgs(1).GetResponseAsync(default(IEnumerable<ChatMessage>)!, default, default);
        await next.DidNotReceiveWithAnyArgs().SendAsync(default!, default);
    }

    [Fact]
    public async Task Observed_IncompleteAnswer_IsRecordedAsFailed_WithItsTokensAndCost()
    {
        using var scope = LlmCallScope.Begin();

        await Should.ThrowAsync<LlmIncompleteException>(() => new ObservedLlmClient(Pool(Chat(ChatFinishReason.Length)), scope).SendAsync(Request()));

        var call = scope.Calls.ShouldHaveSingleItem();
        call.Success.ShouldBeFalse();
        call.OutputTokens.ShouldBe(4_000);
        call.CostUsd.ShouldBeGreaterThan(0m);
    }

    private static LlmRequest Request() => new("s", "u", "claude-opus-5-6", 0.0, 4_000);

    private static PooledChatLlmClient Pool(IChatClient chat, params string[] keys)
        => new("Claude", (_, _) => chat, _ => ValueTask.FromResult<IReadOnlyList<string>>(keys.Length == 0 ? ["k"] : keys), new ApiKeyRouter(TimeProvider.System),
            SdkChatClients.IsRateLimited, _ => null, NullLogger.Instance, TimeSpan.FromMilliseconds(1), classifyError: SdkChatClients.Classify);

    private static IChatClient Claude(HttpClient http) => SdkChatClients.CreateClaude("sk-test", http);

    private static IChatClient Chat(ChatFinishReason finish, int reasoning = 0)
    {
        var chat = Substitute.For<IChatClient>();
        chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"title\":\"Half"))
            {
                FinishReason = finish,
                Usage = new UsageDetails { InputTokenCount = 1_200, OutputTokenCount = 4_000, ReasoningTokenCount = reasoning },
            });
        return chat;
    }

    private sealed class ClaudeSays(string stopReason, string text) : HttpMessageHandler
    {
        private readonly HttpResponseMessage _response = new(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""
                {"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-6",
                 "content":[{"type":"text","text":{{System.Text.Json.JsonSerializer.Serialize(text)}}}],
                 "stop_reason":"{{stopReason}}","stop_sequence":null,"usage":{"input_tokens":1200,"output_tokens":4000 } }
                """, Encoding.UTF8, "application/json"),
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(_response);

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _response.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
