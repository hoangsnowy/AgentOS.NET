// Home and Insights read "0%" on the lab while the last 50 runs had all succeeded: the Board stores "Completed", the
// Workflow pipeline "Done", and the pages counted only the second.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AgentOs.Domain.Llm;
using AgentOs.Domain.Pipeline;
using AgentOs.Modules.Pipeline.Persistence;
using AgentOs.Modules.Pipeline.Persistence.Repositories;
using AgentOs.SharedKernel.Identity;
using AgentOs.Web.Services;
using AgentOs.Web.Shell.UI;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed class RunStatusTests
{
    private static List<PipelineRunSummary> Runs(params string[] statuses) =>
        [.. statuses.Select(s => new PipelineRunSummary(Guid.NewGuid(), s, 0m, 0, DateTimeOffset.UtcNow, null, "x"))];

    [Fact]
    public void SuccessRate_CountsBoardAndWorkflowRuns()
    {
        RunStatus.SuccessRate(Runs("Completed", "Completed", "Done", "Failed")).ShouldBe("75%");
        RunStatus.SuccessRate(Runs("Completed")).ShouldBe("100%");
        RunStatus.SuccessRate(Runs("Failed", "MaxIterationReached")).ShouldBe("0%");
        RunStatus.SuccessRate([]).ShouldBe("—");
        RunStatus.SuccessRate(null).ShouldBe("—");
    }

    [Theory]
    [InlineData("Completed", "Complete", Badge.BadgeVariant.Ok)]
    [InlineData("Done", "Complete", Badge.BadgeVariant.Ok)]
    [InlineData("MaxIterationReached", "Iteration limit", Badge.BadgeVariant.Warn)]
    [InlineData("Failed", "Failed", Badge.BadgeVariant.Err)]
    [InlineData("Something new", "Something new", Badge.BadgeVariant.Default)]
    public void Badge_SaysHowTheRunEnded(string status, string label, Badge.BadgeVariant variant)
    {
        RunStatus.Label(status).ShouldBe(label);
        RunStatus.Variant(status).ShouldBe(variant);
    }

    // The words come from the writers, not from this test: a status one of them stores for a good run must count.
    [Fact]
    public async Task ARunTheBoardSavedAsSuccessful_CountsAsSucceeded()
    {
        var options = new DbContextOptionsBuilder<PipelineDbContext>().UseInMemoryDatabase($"status-{Guid.NewGuid()}").Options;
        await using var db = new PipelineDbContext(options, new Tenant());
        var repo = new PipelineRunRepository(db, new Tenant());
        var now = DateTimeOffset.UtcNow;
        await repo.SaveAgentRunAsync(new AgentRunRecord(Guid.NewGuid(), "Coding · #1", "Coding", true, now, now,
            [new LlmCallRecord("Coding", "m", "RemoteAgent", 1, 1, 0, 0, 0, 0m, TimeSpan.FromSeconds(1), true, null, now)]), "t1");

        RunStatus.SuccessRate(await repo.ListForTenantAsync("t1")).ShouldBe("100%");
        RunStatus.Succeeded(PipelineStatus.Done.ToString()).ShouldBeTrue();
    }

    private sealed class Tenant : ITenantContext
    {
        public string TenantId => "t1";
        public string? UserId => "u";
        public string? UserName => "u";
        public IReadOnlyList<string> Roles => [];
        public bool IsAuthenticated => true;
        public bool IsAdmin => false;
    }
}
