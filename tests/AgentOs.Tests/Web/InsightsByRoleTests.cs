// Insights shows one row per agent role: the 5-agent pipeline files calls as "CodingAgent", the Board's agents as
// "Coding" — on the lab both showed as two separate "Coding" rows.

using System.Linq;
using AgentOs.Modules.Pipeline.Persistence;
using AgentOs.Web.Components.Pages;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed class InsightsByRoleTests
{
    [Fact]
    public void ByRole_MergesTheSameRole_AndSumsEverything()
    {
        CostBucket[] buckets =
        [
            new("CodingAgent", 0.01m, 1000, 200, 3, 100, 10),
            new("Coding", 0m, 5000, 900, 5, 4000, 300),
            new("Reviewer", 0m, 700, 50, 1),
        ];

        var rows = InsightsApp.ByRole(buckets).ToDictionary(b => b.Key);

        rows.Count.ShouldBe(2);
        rows["Coding"].TokensIn.ShouldBe(6000);
        rows["Coding"].Calls.ShouldBe(8);
        rows["Coding"].CacheReadTokens.ShouldBe(4100);
        rows["Coding"].CostUsd.ShouldBe(0.01m);
    }

    [Theory]
    [InlineData("claude-opus-5-6", "claude-opus-5-6")]
    [InlineData("computer-default", "Model not recorded")]
    [InlineData("", "Model not recorded")]
    public void ModelLabel_NeverShowsAnInternalName(string stored, string shown) => InsightsApp.ModelLabel(stored).ShouldBe(shown);

    [Fact]
    public void SpendByModel_OneRowPerName_HighestFirst()
    {
        InsightsApp.SpendByModel([
            new CostBucket("", 0m, 0, 0, 3),
            new CostBucket("computer-default", 0m, 1_000_000, 0, 5),
            new CostBucket("claude-opus-5-6", 0m, 10_000_000, 0, 1),
        ]).ShouldBe([("claude-opus-5-6", 40m), ("Model not recorded", 15m)]);
    }

    // A member's computer names the models: a broken one must not grow the page for everybody.
    [Fact]
    public void SpendByModel_ManyNames_FoldsTheSmallestIntoOneRow()
    {
        var rows = InsightsApp.SpendByModel(Enumerable.Range(1, 500).Select(i => new CostBucket($"made-up-{i}", 0m, i * 1_000_000, 0, 1)));

        rows.Count.ShouldBe(InsightsApp.MaxModelRows);
        rows[0].ShouldBe(("made-up-500", 7500m));
        rows[^1].Label.ShouldBe("491 other models");
        rows.Sum(r => r.Est).ShouldBe(15m * 500 * 501 / 2);
    }

    [Fact]
    public void LatencyByRole_IsCallWeighted()
    {
        AgentLatencyBucket[] buckets = [new("CodingAgent", 1000, 1), new("Coding", 4000, 3)];

        InsightsApp.LatencyByRole(buckets).ShouldHaveSingleItem().AvgLatencyMs.ShouldBe(3250);
    }
}
