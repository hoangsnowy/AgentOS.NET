// Which models a run on a member's computer used, read off `claude -p --output-format stream-json --verbose`. The result
// lines are from a live run (Claude Code 2.1.356): Haiku ran the conversation and gave one task to a Sonnet helper, which
// finished in the background, so the CLI printed two results; then the session was resumed once.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Llm;
using AgentOs.Domain.Sessions;
using AgentOs.Modules.RemoteAgent;
using AgentOs.RemoteAgent;
using AgentOs.SharedKernel.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;
using RemoteExecResult = AgentOs.Modules.RemoteAgent.RemoteExecResult;

namespace AgentOs.Tests.Sessions;

public sealed class CliModelUsageTests
{
    private const string Haiku = "claude-haiku-5-5";
    private const string Sonnet = "claude-sonnet-5-6";

    private const string MainMessage = """{"type":"assistant","parent_tool_use_id":null,"message":{"model":"claude-haiku-5-5","content":[{"type":"tool_use","id":"t1","name":"Agent","input":{"description":"say ok"}}]}}""";
    private const string HelperMessage = """{"type":"assistant","parent_tool_use_id":"t1","message":{"model":"claude-sonnet-5-6","content":[{"type":"text","text":"ok"}]}}""";
    private const string FirstResult = """{"type":"result","subtype":"success","is_error":false,"result":"done","session_id":"s1","usage":{"input_tokens":4,"cache_creation_input_tokens":5883,"cache_read_input_tokens":46097,"output_tokens":356},"modelUsage":{"claude-haiku-5-5":{"inputTokens":4,"outputTokens":356,"cacheReadInputTokens":46097,"cacheCreationInputTokens":5883,"thinkingTokens":180,"canonicalModel":"claude-haiku-5-5"},"claude-sonnet-5-6":{"inputTokens":2,"outputTokens":4,"cacheReadInputTokens":0,"cacheCreationInputTokens":17205,"thinkingTokens":0,"canonicalModel":"claude-sonnet-5-6"}}}""";
    private const string SecondResult = """{"type":"result","subtype":"success","is_error":false,"result":"done","session_id":"s1","usage":{"input_tokens":4,"cache_creation_input_tokens":705,"cache_read_input_tokens":26266,"output_tokens":3},"modelUsage":{"claude-haiku-5-5":{"inputTokens":8,"outputTokens":359,"cacheReadInputTokens":72363,"cacheCreationInputTokens":6588,"thinkingTokens":180,"canonicalModel":"claude-haiku-5-5"},"claude-sonnet-5-6":{"inputTokens":2,"outputTokens":4,"cacheReadInputTokens":0,"cacheCreationInputTokens":17205,"thinkingTokens":0,"canonicalModel":"claude-sonnet-5-6"}}}""";
    private const string ResumedResult = """{"type":"result","subtype":"success","is_error":false,"result":"again","session_id":"s1","usage":{"input_tokens":2,"cache_creation_input_tokens":41,"cache_read_input_tokens":26971,"output_tokens":3},"modelUsage":{"claude-haiku-5-5":{"inputTokens":10,"outputTokens":362,"thinkingTokens":180,"cacheReadInputTokens":99334,"cacheCreationInputTokens":6629,"canonicalModel":"claude-haiku-5-5"},"claude-sonnet-5-6":{"inputTokens":2,"outputTokens":4,"thinkingTokens":0,"cacheReadInputTokens":0,"cacheCreationInputTokens":17205}}}""";

    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static CliRunUsage Usage(string resultLine, IReadOnlyList<CliModelTokens>? before = null, params string[] mainModels) =>
        CliModelUsage.Of(CliProgress.Read(resultLine).Final!, mainModels, before);

    private static CliRunUsage Usage(string resultLine, string mainModel) => Usage(resultLine, null, mainModel);

    private static string ResultWith(string modelUsage) => $$"""{"type":"result","is_error":false,"result":"x","modelUsage":{{modelUsage}}}""";

    [Fact]
    public void Event_CarriesTheModelOfTheRunsOwnConversation_NotAHelpers()
    {
        CliProgress.Read(MainMessage).Model.ShouldBe(Haiku);
        CliProgress.Read(MainMessage).ToolUses.ShouldHaveSingleItem();
        CliProgress.Read(HelperMessage).Model.ShouldBeNull();
        CliProgress.Read("""{"type":"assistant","message":{"model":"<synthetic>","content":[{"type":"text","text":"API Error"}]}}""").Model.ShouldBeNull();
        CliProgress.Read(SecondResult).Model.ShouldBeNull();
    }

    [Fact]
    public void Of_CountsTheWholeRun_HelpersAndEveryTurn()
    {
        var usage = Usage(SecondResult, Haiku);

        usage.Models.ShouldBe([
            new CliModelTokens(Haiku, 8 + 72363 + 6588, 359, 72363, 6588, 180) { Main = true },
            new CliModelTokens(Sonnet, 2 + 17205, 4, 0, 17205),
        ]);
        usage.Tokens.ShouldBe((8 + 72363 + 6588 + 2 + 17205, 363, 72363, 6588 + 17205, 180));
        // The result's own `usage` is the last turn only: 3 of the 363 tokens written.
        CliProgress.Read(SecondResult).Final!.Tokens()!.Value.Output.ShouldBe(3);
    }

    // The run is filed under the model that led it, even when a helper wrote more.
    [Fact]
    public void Of_PutsTheMainModelFirst_EvenWhenAHelperWroteMore()
    {
        Usage(FirstResult, Sonnet).Models.Select(m => m.Model).ShouldBe([Sonnet, Haiku]);
        Usage(FirstResult).Models.Select(m => m.Model).ShouldBe([Haiku, Sonnet]);   // nobody known to lead: the one that wrote most
    }

    // The CLI, the API and each cloud provider spell one model in their own way.
    [Theory]
    [InlineData("claude-opus-5-6[1m]", "claude-opus-5-6")]
    [InlineData("claude-haiku-4-5-20251001", "claude-haiku-4-5")]
    [InlineData("claude-haiku-4-5@20251001", "claude-haiku-4-5")]
    [InlineData("us.anthropic.claude-haiku-4-5-20251001-v1:0", "claude-haiku-4-5")]
    [InlineData("anthropic.claude-opus-5-6-v1", "claude-opus-5-6")]
    [InlineData("gpt-6-sol", "gpt-6-sol")]
    [InlineData("@team/our-model", "@team/our-model")]
    public void Of_NamesAModelTheWayPricesDo(string key, string name)
    {
        var helper = "\"helper\":{\"inputTokens\":1,\"outputTokens\":5000}";

        // Known by its key alone, and still recognised as the model the API says led the conversation.
        Usage(ResultWith($"{{\"{key}\":{{\"inputTokens\":1,\"outputTokens\":2}},{helper}}}"), name).Models[0].Model.ShouldBe(name);
        Usage(ResultWith($"{{\"{name}\":{{\"inputTokens\":1,\"outputTokens\":2}},{helper}}}"), key).Models[0].Model.ShouldBe(name);
    }

    [Fact]
    public void Of_TheSameModelUnderTwoKeys_IsOneEntry()
    {
        var usage = Usage(ResultWith("""
            {"claude-opus-5-6[1m]":{"inputTokens":1,"outputTokens":2,"cacheReadInputTokens":3,"cacheCreationInputTokens":4,"thinkingTokens":1},
             "arn:aws:bedrock:us-east-1:1:application-inference-profile/x":{"inputTokens":10,"outputTokens":20,"canonicalModel":"claude-opus-5-6"},
             "broken":7}
            """));

        usage.Models.ShouldHaveSingleItem().ShouldBe(new CliModelTokens("claude-opus-5-6", 18, 22, 3, 4, 1));
        usage.Session.Count.ShouldBe(2);
    }

    [Fact]
    public void Of_ACliWithoutModelUsage_StillNamesTheModel_AndTakesTheTokensFromUsage()
    {
        const string old = """{"type":"result","is_error":false,"result":"x","usage":{"input_tokens":4,"output_tokens":356,"cache_read_input_tokens":10,"output_tokens_details":{"thinking_tokens":180}}}""";
        var usage = CliModelUsage.Of(CliProgress.Read(old).Final!, ["claude-opus-5-6[1m]", Sonnet], null);

        usage.Models.ShouldHaveSingleItem().Model.ShouldBe(Sonnet);   // the last one in charge (a fallback took over)
        usage.Tokens.ShouldBe((14, 356, 10, 0, 180));
        // Resumed, it has nothing to take off, and keeps its name.
        CliModelUsage.Of(CliProgress.Read(old).Final!, [Sonnet], usage.Session).Models.ShouldHaveSingleItem().Model.ShouldBe(Sonnet);
        Usage(old).Models.ShouldBeEmpty();
        Usage("""{"type":"result","is_error":false,"result":"x"}""").Tokens.ShouldBeNull();
    }

    [Fact]
    public void Of_HugeOrNegativeCounts_StayInRange()
    {
        var model = Usage(ResultWith("""{"m":{"inputTokens":9000000000,"cacheReadInputTokens":2000000000,"outputTokens":-5}}""")).Models.ShouldHaveSingleItem();

        model.InputTokens.ShouldBe(int.MaxValue);
        model.OutputTokens.ShouldBe(0);
    }

    // `--resume` starts from the session's earlier figures: counting them again would charge the first run twice.
    [Fact]
    public void Of_AResumedSession_CountsOnlyWhatTheFollowUpUsed()
    {
        var followUp = Usage(ResumedResult, Usage(SecondResult, Haiku).Session, Haiku);

        followUp.Models.ShouldHaveSingleItem().ShouldBe(new CliModelTokens(Haiku, 2 + 26971 + 41, 3, 26971, 41) { Main = true });
        // …which is what that turn's own `usage` says.
        followUp.Tokens.ShouldBe(CliProgress.Read(ResumedResult).Final!.Tokens());
    }

    // The CLI restores an earlier model's entry without its canonicalModel (see ResumedResult): the same key must still be
    // the same model, or the whole first run would be charged again.
    [Theory]
    [InlineData("claude-haiku-4-5-20251001")]
    [InlineData("arn:aws:bedrock:us-east-1:1:application-inference-profile/x")]
    public void Of_AResumedSession_KnowsAModelThatLostItsCanonicalName(string key)
    {
        var first = Usage(ResultWith($$$"""{"{{{Haiku}}}":{"inputTokens":100,"outputTokens":10},"{{{key}}}":{"inputTokens":900,"outputTokens":90,"canonicalModel":"claude-haiku-4-5"}}"""), Haiku);
        first.Models.Select(m => m.Model).ShouldBe([Haiku, "claude-haiku-4-5"]);

        var idle = ResultWith($$$"""{"{{{Haiku}}}":{"inputTokens":105,"outputTokens":11},"{{{key}}}":{"inputTokens":900,"outputTokens":90}}""");
        Usage(idle, first.Session, Haiku).Tokens.ShouldBe((5, 1, 0, 0, 0));

        var busy = ResultWith($$$"""{"{{{Haiku}}}":{"inputTokens":105,"outputTokens":11},"{{{key}}}":{"inputTokens":907,"outputTokens":93}}""");
        Usage(busy, first.Session, Haiku).Models.ShouldBe([new CliModelTokens(Haiku, 5, 1, 0, 0) { Main = true }, new CliModelTokens("claude-haiku-4-5", 7, 3, 0, 0)]);
    }

    [Fact]
    public void Of_ACliThatStartsCountingAgain_SubtractsNothing()
    {
        var run = Usage(FirstResult, Haiku);

        Usage(FirstResult, Usage(SecondResult, Haiku).Session, Haiku).Models.ShouldBe(run.Models);   // smaller than before
        Usage(FirstResult, [new CliModelTokens("claude-opus-5-6", 1, 1, 0, 0) { Key = "claude-opus-5-6" }], Haiku).Models.ShouldBe(run.Models);   // a model it no longer lists
    }

    [Fact]
    public void AKeptRun_RemembersWhatItsSessionUsed_ForItsFollowUp()
    {
        var folder = Directory.CreateTempSubdirectory("agentos-kept-").FullName;
        try
        {
            var kept = new RunContinuation();
            kept.Park("req-1", folder, "s1", false, DateTimeOffset.UtcNow, Usage(SecondResult, Haiku).Session);

            Usage(ResumedResult, kept.Take("req-1", DateTimeOffset.UtcNow).ShouldNotBeNull().Used, Haiku).Tokens!.Value.Output.ShouldBe(3);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // ── The wire and the server ────────────────────────────────────────────────────────────────

    // The runner's record and the server's are twins joined only by their JSON names.
    [Fact]
    public void Wire_TheServerReadsWhatTheRunnerWrites()
    {
        var reply = new RunnerReply("req-1", true, "done", null) { Resumed = true }.With(Usage(SecondResult, Haiku));
        var json = JsonSerializer.Serialize(reply, JsonSerializerOptions.Web);

        json.ShouldNotContain("\"main\"");
        json.ShouldNotContain("\"key\"");
        var read = JsonSerializer.Deserialize<RemoteExecResult>(json, JsonSerializerOptions.Web).ShouldNotBeNull();
        read.ShouldBe(new RemoteExecResult("req-1", true, "done", null)
        {
            InputTokens = 96_166, OutputTokens = 363, CacheReadTokens = 72_363, CacheWriteTokens = 23_793, ReasoningTokens = 180, Resumed = true, Models = read.Models,
        });
        read.Models.ShouldBe(TwoModels);
        RunnerUsage.Read(read).Split.ShouldBe(TwoModels);
    }

    private static readonly ModelUsage[] TwoModels = [new(Haiku, 78_959, 359, 72_363, 6_588, 180), new(Sonnet, 17_207, 4, 0, 17_205)];

    private static RemoteExecResult Reply(IReadOnlyList<ModelUsage>? models, int? input = 96_166, int? output = 363, int? read = 72_363, int? write = 23_793, int? reasoning = 180) =>
        new("req-1", true, "{}", null) { InputTokens = input, OutputTokens = output, CacheReadTokens = read, CacheWriteTokens = write, ReasoningTokens = reasoning, Models = models };

    [Theory]
    [InlineData("<b>x</b>")]
    [InlineData("line\nbreak")]
    [InlineData("ends-with-newline\n")]
    [InlineData("two words")]
    [InlineData("")]
    [InlineData(null)]
    public void Usage_ANameThatIsNoModelId_IsNotUsed_AndNoHelperTakesItsPlace(string? name)
    {
        RunnerUsage.Read(Reply([TwoModels[0] with { Model = name! }, TwoModels[1]])).ShouldSatisfyAllConditions(
            u => u.Model.ShouldBeNull(), u => u.Split.ShouldBeEmpty(), u => u.Tokens!.Input.ShouldBe(96_166));
        RunnerUsage.Read(Reply([TwoModels[0], TwoModels[1] with { Model = name! }])).ShouldSatisfyAllConditions(
            u => u.Model.ShouldBe(Haiku), u => u.Split.ShouldBeEmpty());
    }

    [Fact]
    public void Usage_ASplitThatIsNotTheTotals_IsDropped()
    {
        RunnerUsage.Read(Reply(TwoModels)).Split.ShouldBe(TwoModels);

        IReadOnlyList<ModelUsage>[] wrong =
        [
            [TwoModels[0] with { InputTokens = 2_000_000_000 }, TwoModels[1]],
            [TwoModels[0] with { OutputTokens = 360 }, TwoModels[1]],
            [TwoModels[0] with { CacheReadTokens = 1 }, TwoModels[1]],
            [TwoModels[0] with { CacheWriteTokens = 1 }, TwoModels[1]],
            [TwoModels[0] with { ReasoningTokens = 5_000 }, TwoModels[1]],
            [TwoModels[0] with { InputTokens = 96_167 }, TwoModels[1] with { InputTokens = -1, CacheWriteTokens = 0 }],
            [TwoModels[0], TwoModels[1] with { Model = Haiku }],
            [TwoModels[0], TwoModels[1], null!],
            [.. TwoModels, .. Enumerable.Range(0, RunnerUsage.MaxModels).Select(i => new ModelUsage($"m{i}", 0, 0))],
        ];
        foreach (var models in wrong) { RunnerUsage.Read(Reply(models)).ShouldSatisfyAllConditions(u => u.Split.ShouldBeEmpty(), u => u.Model.ShouldBe(Haiku)); }
        RunnerUsage.Read(Reply(null)).ShouldSatisfyAllConditions(u => u.Model.ShouldBeNull(), u => u.Split.ShouldBeEmpty());
        RunnerUsage.Read(Reply([new ModelUsage(new string('a', 128), 1, 1)])).Model.ShouldNotBeNull();
        RunnerUsage.Read(Reply([new ModelUsage(new string('a', 129), 1, 1)])).Model.ShouldBeNull();   // longer than the column
    }

    [Fact]
    public void Usage_ImpossibleTotals_AreNotBelieved()
    {
        RunnerUsage.Read(Reply(TwoModels, input: -2_000_000_000)).ShouldSatisfyAllConditions(u => u.Tokens.ShouldBeNull(), u => u.Split.ShouldBeEmpty());
        RunnerUsage.Read(Reply(TwoModels, output: -1)).Tokens.ShouldBeNull();
        RunnerUsage.Read(Reply(TwoModels, input: null)).Tokens.ShouldBeNull();
        RunnerUsage.Read(Reply(null, 100, 10, 500, 500, int.MaxValue)).Tokens.ShouldBe(new TokenUsage(100, 10, 100, 0, 10));
        RunnerUsage.Read(Reply(null, 100, 10, -5, 60, -1)).Tokens.ShouldBe(new TokenUsage(100, 10, 0, 60, 0));
        RunnerUsage.Read(Reply(null, 100, 10, null, null, null)).Tokens.ShouldBe(new TokenUsage(100, 10));
    }

    private sealed class Feed : ISessionRunFeed
    {
        public List<SessionRunEvent> Events { get; } = [];
        public void Publish(SessionRunEvent evt) => Events.Add(evt);
        public IAsyncEnumerable<SessionRunEvent> Subscribe(string tenantId, CancellationToken ct) => throw new NotSupportedException();
    }

    private static async Task<(LlmResponse Response, Feed Feed)> SendAsync(string requestModel, RemoteExecResult reply)
    {
        var broker = new InProcessRemoteAgentBroker();
        using var reg = broker.RegisterRunner("conn-1", new RunnerConnection(Guid.NewGuid(), "t1", "u1"));
        broker.Dispatched += d => broker.CompleteFromServer(reply with { Id = d.Request.Id });
        var feed = new Feed();
        var client = new RemoteAgentLlmClient(broker, new ServiceCollection().AddSingleton<ISessionRunFeed>(feed).BuildServiceProvider(),
            NullLogger<RemoteAgentLlmClient>.Instance);
        using (AmbientIdentity.Push("t1", "u1", Guid.NewGuid()))
        {
            return (await client.SendAsync(new LlmRequest("s", "u", requestModel)), feed);
        }
    }

    [Fact]
    public async Task Client_ReportsTheModelsThatRan_NotTheOneAskedFor()
    {
        var (response, feed) = await SendAsync("claude-opus-5-6", Reply(TwoModels));

        response.Model.ShouldBe(Haiku);
        response.Models.ShouldBe(TwoModels);
        response.ReasoningTokens.ShouldBe(180);
        feed.Events.ShouldHaveSingleItem().Message.ShouldBe($"Ran on {Haiku}, with help from {Sonnet} — 96,166 tokens in, 363 out.");
    }

    [Fact]
    public async Task Client_OneModel_HasNoSplit()
    {
        var (response, feed) = await SendAsync("", Reply([new ModelUsage("claude-opus-5-6", 96_166, 363, 72_363, 23_793)]));

        response.Model.ShouldBe("claude-opus-5-6");
        response.Models.ShouldBeEmpty();
        feed.Events.ShouldHaveSingleItem().Message.ShouldBe("Ran on claude-opus-5-6 — 96,166 tokens in, 363 out.");
    }

    // Offline or estimated numbers are never shown as real usage: a CLI that names its model but counts nothing.
    [Fact]
    public async Task Client_AModelWithoutCounts_IsRecorded_ButNoEstimateIsStatedAsFact()
    {
        var (response, feed) = await SendAsync("", Reply([new ModelUsage(Haiku, 0, 0)], null, null, null, null, null));

        response.Model.ShouldBe(Haiku);
        response.InputTokens.ShouldBeGreaterThan(0);   // the estimate
        feed.Events.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("", RemoteAgentLlmClient.ComputerDefaultModel)]
    [InlineData("claude-opus-5-6", "claude-opus-5-6")]
    public async Task Client_AnOlderRunner_KeepsTheNameItHadBefore(string asked, string recorded)
    {
        var (response, feed) = await SendAsync(asked, Reply(null));

        response.Model.ShouldBe(recorded);
        feed.Events.ShouldBeEmpty();
    }
}
