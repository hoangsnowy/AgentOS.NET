// Metrics first for the Board's agents: inside an LlmCallScope every call is recorded, and an agent run is stored so
// Insights counts it (Insights showed nothing while Autopilot's agents worked all day).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Llm;
using AgentOs.Modules.Llm;
using AgentOs.Modules.Pipeline.Agents;
using AgentOs.Modules.Pipeline.Metrics;
using AgentOs.Modules.Pipeline.Persistence;
using AgentOs.Modules.Pipeline.Persistence.Repositories;
using AgentOs.SharedKernel.Identity;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Metrics;

public sealed class AgentRunMetricsTests
{
    private static LlmRequest Req(string? role = "Reviewer") => new("sys", "user", "claude-sonnet-4-6") { AgentRole = role };

    [Fact]
    public void Scope_InnermostWins_AndRestoresOnDispose()
    {
        LlmCallScope.Current.ShouldBeNull();
        using (var outer = LlmCallScope.Begin())
        {
            using (var inner = LlmCallScope.Begin())
            {
                LlmCallScope.Current.ShouldBeSameAs(inner);
            }
            LlmCallScope.Current.ShouldBeSameAs(outer);
        }
        LlmCallScope.Current.ShouldBeNull();
    }

    [Fact]
    public async Task Observed_RecordsASuccessfulCall()
    {
        ModelUsage[] split = [new("claude-sonnet-4-6", 1000, 200, 100), new("claude-haiku-5-5", 200, 100)];
        var inner = Substitute.For<ILlmClient>();
        inner.Provider.Returns("RemoteAgent");
        inner.SendAsync(Arg.Any<LlmRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmResponse("ok", 1200, 300, 0m, TimeSpan.FromSeconds(42), "claude-sonnet-4-6", "RemoteAgent") { CacheReadTokens = 100, Models = split });
        using var scope = LlmCallScope.Begin();

        await new ObservedLlmClient(inner, scope).SendAsync(Req());

        var call = scope.Calls.ShouldHaveSingleItem();
        call.Models.ShouldBe(split);
        call.AgentRole.ShouldBe("Reviewer");
        call.InputTokens.ShouldBe(1200);
        call.CacheReadTokens.ShouldBe(100);
        call.Provider.ShouldBe("RemoteAgent");
        call.Latency.ShouldBe(TimeSpan.FromSeconds(42));
        call.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task Observed_RecordsAFailedCall_AndRethrows()
    {
        var inner = Substitute.For<ILlmClient>();
        inner.Provider.Returns("RemoteAgent");
        inner.SendAsync(Arg.Any<LlmRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("runner timed out"));
        using var scope = LlmCallScope.Begin();

        await Should.ThrowAsync<TimeoutException>(() => new ObservedLlmClient(inner, scope).SendAsync(Req()));

        var call = scope.Calls.ShouldHaveSingleItem();
        call.Success.ShouldBeFalse();
        call.Error.ShouldBe("runner timed out");
    }

    private sealed class FixedTenant(string id) : ITenantContext
    {
        public string TenantId { get; } = id;
        public string? UserId => "u";
        public string? UserName => "u";
        public IReadOnlyList<string> Roles { get; } = [];
        public bool IsAuthenticated => true;
        public bool IsAdmin => false;
    }

    // A Coding run on Opus that gave part of the work to a Sonnet helper: each model is charged its own tokens, and the
    // totals count the run once.
    [Fact]
    public async Task SaveAgentRun_OnTwoModels_CountsEachModelsOwnTokens()
    {
        var options = new DbContextOptionsBuilder<PipelineDbContext>().UseInMemoryDatabase($"agentrun-{Guid.NewGuid()}").Options;
        var now = DateTimeOffset.UtcNow;
        await using (var db = new PipelineDbContext(options, new FixedTenant("t1")))
        {
            await new PipelineRunRepository(db, new FixedTenant("t1")).SaveAgentRunAsync(
                new AgentRunRecord(Guid.NewGuid(), "Coding · #15", "Coding", true, now, now, [TwoModels(now), OneModel(now)]), "t1");
        }

        await using var read = new PipelineDbContext(options, new FixedTenant("x"));
        var sum = await new PipelineRunRepository(read, new FixedTenant("x")).GetCostSummaryForTenantAsync("t1");

        ShouldCountEachModel(sum);
        (await read.RunMetrics.IgnoreQueryFilters().Where(m => m.TokensIn == 100).SingleAsync()).ModelUsage.ShouldBeNull();   // one model: no split stored
    }

    // A Workflow or pipeline run takes another way to the same table: LlmResponse → AgentMetrics → RunMetric → SaveAsync.
    [Fact]
    public async Task SaveRun_OnTwoModels_KeepsTheSplitFromTheResponseToTheTable()
    {
        var options = new DbContextOptionsBuilder<PipelineDbContext>().UseInMemoryDatabase($"agentrun-{Guid.NewGuid()}").Options;
        var now = DateTimeOffset.UtcNow;
        var (two, one) = (TwoModels(now), OneModel(now));
        LlmResponse Response(LlmCallRecord c) => new("x", c.InputTokens, c.OutputTokens, c.CostUsd, c.Latency, c.Model, c.Provider)
        {
            CacheReadTokens = c.CacheReadTokens, CacheWriteTokens = c.CacheWriteTokens, Models = c.Models,
        };
        MetricsMapper.From(Response(two)).Models.ShouldBe(two.Models);
        System.Text.Json.JsonSerializer.Serialize(MetricsMapper.From(Response(two))).ShouldNotContain("Models");   // not in the stored result or the API
        var runId = Guid.NewGuid();
        var result = new AgentOs.Domain.Pipeline.PipelineResult(new AgentOs.Domain.Pipeline.UserStory("s", 1, "en"), null!, null!, null!, [],
            AgentOs.Domain.Pipeline.PipelineStatus.Done, AgentOs.Domain.AgentMetrics.Empty);
        await using (var db = new PipelineDbContext(options, new FixedTenant("t1")))
        {
            await new PipelineRunRepository(db, new FixedTenant("t1")).SaveAsync(new PipelineRunRecord(runId, result,
                [RunMetricFactory.From(Response(two), "Coding", true, null), RunMetricFactory.From(Response(one), "Coding", true, null)], now, now));
        }

        await using var read = new PipelineDbContext(options, new FixedTenant("t1"));
        var repo = new PipelineRunRepository(read, new FixedTenant("t1"));
        ShouldCountEachModel(await repo.GetCostSummaryForTenantAsync("t1"));
        (await repo.GetAsync(runId)).ShouldNotBeNull().Metrics.Select(m => m.Models.Count).ShouldBe([2, 0]);
    }

    // Two absurd reports in one run: the sum passes the 32-bit column, and the run is still stored.
    [Fact]
    public async Task SaveAgentRun_TotalsPastTheColumn_AreCapped_NotLost()
    {
        var options = new DbContextOptionsBuilder<PipelineDbContext>().UseInMemoryDatabase($"agentrun-{Guid.NewGuid()}").Options;
        var now = DateTimeOffset.UtcNow;
        await using var db = new PipelineDbContext(options, new FixedTenant("t1"));
        var huge = OneModel(now) with { InputTokens = int.MaxValue, OutputTokens = int.MaxValue };

        await new PipelineRunRepository(db, new FixedTenant("t1")).SaveAgentRunAsync(
            new AgentRunRecord(Guid.NewGuid(), "Coding · #15", "Coding", true, now, now, [huge, huge]), "t1");

        var run = await db.PipelineRuns.IgnoreQueryFilters().SingleAsync();
        run.TotalTokensIn.ShouldBe(int.MaxValue);
        run.TotalTokensOut.ShouldBe(int.MaxValue);
    }

    internal static LlmCallRecord TwoModels(DateTimeOffset at) =>
        new("Coding", "claude-opus-5-6", "RemoteAgent", 1000, 90, 700, 200, 0, 0.5m, TimeSpan.FromSeconds(3), true, null, at)
        {
            Models = [new ModelUsage("claude-opus-5-6", 800, 40, 700, 50), new ModelUsage("claude-sonnet-5-6", 200, 50, 0, 150)],
        };

    internal static LlmCallRecord OneModel(DateTimeOffset at) =>
        new("Coding", "claude-opus-5-6", "RemoteAgent", 100, 10, 0, 0, 0, 0.25m, TimeSpan.FromSeconds(3), true, null, at);

    internal static void ShouldCountEachModel(CostSummary sum)
    {
        sum.CallCount.ShouldBe(2);
        sum.TotalTokensIn.ShouldBe(1100);
        sum.TotalTokensOut.ShouldBe(100);
        sum.ByModel.ShouldBe([
            new CostBucket("claude-opus-5-6", 0.75m, 900, 50, 2, 700, 50),
            new CostBucket("claude-sonnet-5-6", 0m, 200, 50, 1, 0, 150),
        ]);
        sum.ByAgent.ShouldHaveSingleItem().TokensIn.ShouldBe(1100);
    }

    [Fact]
    public async Task SaveAgentRun_IsCountedByTheCostSummary()
    {
        var options = new DbContextOptionsBuilder<PipelineDbContext>().UseInMemoryDatabase($"agentrun-{Guid.NewGuid()}").Options;
        var now = DateTimeOffset.UtcNow;
        LlmCallRecord Call(string? role, int input, bool ok = true) =>
            new(role, "claude-sonnet-4-6", "RemoteAgent", input, 100, 0, 0, 0, 0m, TimeSpan.FromSeconds(3), ok, ok ? null : "x", now);

        await using (var db = new PipelineDbContext(options, new FixedTenant("t1")))
        {
            await new PipelineRunRepository(db, new FixedTenant("t1")).SaveAgentRunAsync(
                new AgentRunRecord(Guid.NewGuid(), "Coding · #15 Build SVG game viewer", "Coding", true, now, now, [Call(null, 1000), Call("Reviewer", 500)]), "t1");
        }

        await using var read = new PipelineDbContext(options, new FixedTenant("x"));
        var repo = new PipelineRunRepository(read, new FixedTenant("x"));
        var sum = await repo.GetCostSummaryForTenantAsync("t1");

        sum.CallCount.ShouldBe(2);
        sum.RunCount.ShouldBe(1);
        sum.TotalTokensIn.ShouldBe(1500);
        sum.ByAgent.Select(b => b.Key).ShouldBe(["Coding", "Reviewer"], ignoreOrder: true);
        (await repo.ListForTenantAsync("t1")).ShouldHaveSingleItem().UserStoryPreview.ShouldContain("#15");
    }
}
