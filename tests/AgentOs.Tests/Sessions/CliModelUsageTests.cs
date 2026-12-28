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

    private static IReadOnlyList<CliModelTokens> Models(string resultLine, params string[] mainModels) =>
        CliModelUsage.Read(CliProgress.Read(resultLine).Final!.ModelUsage, mainModels);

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
    public void Read_CountsTheWholeRun_HelpersAndEveryTurn()
    {
        var models = Models(SecondResult, Haiku);

        models.ShouldBe([
            new CliModelTokens(Haiku, 8 + 72363 + 6588, 359, 72363, 6588, 180, Main: true),
            new CliModelTokens(Sonnet, 2 + 17205, 4, 0, 17205),
        ]);
        CliModelUsage.Total(models).ShouldBe((8 + 72363 + 6588 + 2 + 17205, 363, 72363, 6588 + 17205, 180));
        // The result's own `usage` is the last turn only: 3 of the 363 tokens written.
        CliProgress.Read(SecondResult).Final!.Tokens()!.Value.Output.ShouldBe(3);
    }

    // The run is filed under the model that led it, even when a helper wrote more.
    [Fact]
    public void Read_PutsTheMainModelFirst_EvenWhenAHelperWroteMore()
    {
        Models(FirstResult, Sonnet).Select(m => m.Model).ShouldBe([Sonnet, Haiku]);
        Models(FirstResult).Select(m => m.Model).ShouldBe([Haiku, Sonnet]);   // nobody known to lead: the one that wrote most
    }

    [Fact]
    public void Read_NamesTheSameModelOnce_WhateverItsVariantDateOrCloudPrefix()
    {
        var usage = Json("""
            {"claude-opus-5-6[1m]":{"inputTokens":1,"outputTokens":2,"cacheReadInputTokens":3,"cacheCreationInputTokens":4,"thinkingTokens":1},
             "us.anthropic.claude-opus-5-6-v1:0":{"inputTokens":10,"outputTokens":20,"canonicalModel":"claude-opus-5-6"},
             "claude-haiku-4-5-20251001":{"inputTokens":5,"outputTokens":50,"canonicalModel":"claude-haiku-4-5"},
             "broken":7}
            """);

        CliModelUsage.Read(usage, ["us.anthropic.claude-opus-5-6-v1:0"]).ShouldBe([
            new CliModelTokens("claude-opus-5-6", 18, 22, 3, 4, 1, Main: true),
            new CliModelTokens("claude-haiku-4-5", 5, 50, 0, 0),
        ]);
    }

    [Fact]
    public void Read_ACliWithoutModelUsage_StillNamesTheModel_AndLeavesTheTokensToUsage()
    {
        var models = CliModelUsage.Read(null, ["claude-opus-5-6[1m]", Sonnet]);

        models.ShouldHaveSingleItem().Model.ShouldBe(Sonnet);   // the last one in charge (a fallback took over)
        CliModelUsage.Total(models).ShouldBeNull();
        CliModelUsage.Read(null, []).ShouldBeEmpty();
        CliModelUsage.Read(Json("[]"), []).ShouldBeEmpty();
    }

    [Fact]
    public void Read_HugeOrNegativeCounts_StayInRange()
    {
        var model = CliModelUsage.Read(Json("""{"m":{"inputTokens":9000000000,"cacheReadInputTokens":2000000000,"outputTokens":-5}}"""), []).ShouldHaveSingleItem();

        model.InputTokens.ShouldBe(int.MaxValue);
        model.OutputTokens.ShouldBe(0);
    }

    // `--resume` starts from the session's earlier figures: counting them again would charge the first run twice.
    [Fact]
    public void Since_AResumedSession_CountsOnlyWhatTheFollowUpUsed()
    {
        var followUp = CliModelUsage.Since(Models(ResumedResult, Haiku), Models(SecondResult, Haiku));

        followUp.ShouldHaveSingleItem().ShouldBe(new CliModelTokens(Haiku, 2 + 26971 + 41, 3, 26971, 41, 0, Main: true));
        // …which is what that turn's own `usage` says.
        CliModelUsage.Total(followUp).ShouldBe(CliProgress.Read(ResumedResult).Final!.Tokens());
    }

    [Fact]
    public void Since_WithoutEarlierFigures_OrACliThatStartsCountingAgain_SubtractsNothing()
    {
        var run = Models(FirstResult, Haiku);

        CliModelUsage.Since(run, null).ShouldBe(run);
        CliModelUsage.Since(run, []).ShouldBe(run);
        CliModelUsage.Since(run, Models(SecondResult, Haiku)).ShouldBe(run);   // smaller than before: not cumulative
        CliModelUsage.Since(run, [new CliModelTokens("claude-opus-5-6", 1, 1, 0, 0)]).ShouldBe(run);   // a model it no longer lists
    }

    [Fact]
    public void AKeptRun_RemembersWhatItUsed_ForItsFollowUp()
    {
        var folder = Directory.CreateTempSubdirectory("agentos-kept-").FullName;
        try
        {
            var kept = new RunContinuation();
            kept.Park("req-1", folder, "s1", false, DateTimeOffset.UtcNow, Models(SecondResult, Haiku));

            kept.Take("req-1", DateTimeOffset.UtcNow).ShouldNotBeNull().Used.Count.ShouldBe(2);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // ── The wire and the server ────────────────────────────────────────────────────────────────

    // The runner's record and the server's are twins joined only by their JSON names.
    [Fact]
    public void Wire_TheServerReadsWhatTheRunnerWrites()
    {
        var json = JsonSerializer.Serialize(Models(SecondResult, Haiku), JsonSerializerOptions.Web);

        json.ShouldNotContain("main", Case.Insensitive);
        JsonSerializer.Deserialize<List<ModelUsage>>(json, JsonSerializerOptions.Web).ShouldBe([
            new ModelUsage(Haiku, 78959, 359, 72363, 6588, 180),
            new ModelUsage(Sonnet, 17207, 4, 0, 17205),
        ]);
    }

    [Fact]
    public void Clean_KeepsOnlyWhatReadsLikeAModel()
    {
        RunnerModels.Clean(null).ShouldBeEmpty();
        RunnerModels.Clean([
            new ModelUsage("claude-opus-5-6", 100, 10, 500, 500, 99),
            new ModelUsage("claude-opus-5-6", 1, 1),
            new ModelUsage("<b>x</b>", 1, 1),
            new ModelUsage("line\nbreak", 1, 1),
            new ModelUsage("ends-with-newline\n", 1, 1),
            new ModelUsage(new string('a', 129), 1, 1),
            new ModelUsage("", 1, 1),
            new ModelUsage(null!, 1, 1),
            null!,
            new ModelUsage("us.anthropic.claude-sonnet-5-6-v1:0", -1, -1, -1, -1, -1),
        ]).ShouldBe([
            new ModelUsage("claude-opus-5-6", 100, 10, 100, 0, 10),
            new ModelUsage("us.anthropic.claude-sonnet-5-6-v1:0", 0, 0),
        ]);
        RunnerModels.Clean([.. Enumerable.Range(0, 50).Select(i => new ModelUsage($"m{i}", 1, 1))]).Count.ShouldBe(RunnerModels.MaxModels);
    }

    private sealed class Feed : ISessionRunFeed
    {
        public List<SessionRunEvent> Events { get; } = [];
        public void Publish(SessionRunEvent evt) => Events.Add(evt);
        public IAsyncEnumerable<SessionRunEvent> Subscribe(string tenantId, CancellationToken ct) => throw new NotSupportedException();
    }

    private static async Task<(LlmResponse Response, Feed Feed)> SendAsync(string requestModel, IReadOnlyList<ModelUsage>? reported)
    {
        var broker = new InProcessRemoteAgentBroker();
        using var reg = broker.RegisterRunner("conn-1", new RunnerConnection(Guid.NewGuid(), "t1", "u1"));
        broker.Dispatched += d => broker.CompleteFromServer(new RemoteExecResult(d.Request.Id, true, "{}", null)
        {
            InputTokens = 96_166, OutputTokens = 363, CacheReadTokens = 72_363, CacheWriteTokens = 23_793, ReasoningTokens = 180, Models = reported,
        });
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
        ModelUsage[] ran = [new(Haiku, 78959, 359, 72363, 6588, 180), new(Sonnet, 17207, 4, 0, 17205)];

        var (response, feed) = await SendAsync("claude-opus-5-6", ran);

        response.Model.ShouldBe(Haiku);
        response.Models.ShouldBe(ran);
        response.ReasoningTokens.ShouldBe(180);
        feed.Events.ShouldHaveSingleItem().Message.ShouldBe($"Ran on {Haiku}, with help from {Sonnet} — 96,166 tokens in, 363 out.");
    }

    [Fact]
    public async Task Client_OneModel_HasNoSplit()
    {
        var (response, feed) = await SendAsync("", [new ModelUsage("claude-opus-5-6", 96_166, 363, 72_363, 23_793)]);

        response.Model.ShouldBe("claude-opus-5-6");
        response.Models.ShouldBeEmpty();
        feed.Events.ShouldHaveSingleItem().Message.ShouldBe("Ran on claude-opus-5-6 — 96,166 tokens in, 363 out.");
    }

    [Theory]
    [InlineData("", RemoteAgentLlmClient.ComputerDefaultModel)]
    [InlineData("claude-opus-5-6", "claude-opus-5-6")]
    public async Task Client_AnOlderRunner_KeepsTheNameItHadBefore(string asked, string recorded)
    {
        var (response, feed) = await SendAsync(asked, null);

        response.Model.ShouldBe(recorded);
        feed.Events.ShouldBeEmpty();
    }
}
