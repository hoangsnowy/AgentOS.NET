// A dependency that isn't on the board — a merged pull request, an issue nobody added to the project — must not hold a
// ticket forever (found on the lab: "Depends on #130", a merged pull request, kept a ready ticket waiting for weeks).

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Web.Services.Orchestration;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed class OffBoardDependenciesTests
{
    private const string Repo = "octo/shop";
    private static readonly Guid Board = Guid.NewGuid();

    private readonly Clock _clock = new();
    private readonly List<int> _asked = [];
    private readonly Dictionary<int, bool?> _source = [];
    private readonly OffBoardDependencies _dependencies;

    public OffBoardDependenciesTests() => _dependencies = new OffBoardDependencies(_clock);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private Task<IReadOnlyList<int>> WaitsForAsync(IReadOnlyList<int> dependsOn, IReadOnlySet<int> onBoard, string repo = Repo) =>
        _dependencies.WaitsForAsync(Board, repo, dependsOn, onBoard, (number, _) =>
        {
            _asked.Add(number);
            return Task.FromResult(_source[number]);
        }, CancellationToken.None);

    [Fact]
    public async Task WaitsFor_MergedPullRequestOffTheBoard_LetsTheTicketStart()
    {
        _source[130] = true;

        var waits = await WaitsForAsync([122, 124, 130], new HashSet<int> { 122, 124, 125 });

        waits.ShouldBe([122, 124]);
        var plan = new List<PlanTicket>
        {
            new(122, Open: false, AiReady: true, 1, [], HasLiveTask: true),
            new(124, Open: false, AiReady: true, 1, [], HasLiveTask: true),
            new(125, Open: true, AiReady: true, 2, waits, HasLiveTask: false),
        };
        AutopilotPlanner.Decide(AutopilotMode.Build, plan, []).ShouldHaveSingleItem()
            .ShouldBeOfType<AutopilotAction.StartTicket>().Number.ShouldBe(125);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task WaitsFor_OpenOrUnknownOffTheBoard_StillHoldsTheTicket(bool? done)
    {
        _source[318] = done;
        (await WaitsForAsync([318], new HashSet<int> { 125 })).ShouldBe([318]);
    }

    [Fact]
    public async Task WaitsFor_EverythingOnTheBoard_AsksNobody()
    {
        (await WaitsForAsync([3, 4], new HashSet<int> { 3, 4, 5 })).ShouldBe([3, 4]);
        _asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task WaitsFor_AsksADoneOneOnce_AndAnOpenOneAgainLater()
    {
        _source[7] = true;
        _source[8] = false;
        var board = new HashSet<int> { 1 };

        await WaitsForAsync([7, 8], board);
        await WaitsForAsync([7, 8], board);
        _asked.ShouldBe([7, 8]);

        _source[8] = true;
        _clock.Now += OffBoardDependencies.AskAgainAfter;
        (await WaitsForAsync([7, 8], board)).ShouldBeEmpty();
        _asked.ShouldBe([7, 8, 8]);
    }

    [Fact]
    public async Task WaitsFor_SameNumberInAnotherRepository_IsAskedOnItsOwn()
    {
        _source[7] = true;
        await WaitsForAsync([7], new HashSet<int>());
        _source[7] = false;
        (await WaitsForAsync([7], new HashSet<int>(), "octo/other")).ShouldBe([7]);
    }

    [Fact]
    public async Task WaitsFor_SourceDoesNotAnswer_HoldsTheTicket_AndAsksAgainNextPass()
    {
        var calls = 0;
        Task<bool?> Flaky(int number, CancellationToken ct) =>
            ++calls == 1 ? Task.FromException<bool?>(new HttpRequestException("down")) : Task.FromResult<bool?>(true);

        (await _dependencies.WaitsForAsync(Board, Repo, [9], new HashSet<int>(), Flaky, CancellationToken.None)).ShouldBe([9]);
        (await _dependencies.WaitsForAsync(Board, Repo, [9], new HashSet<int>(), Flaky, CancellationToken.None)).ShouldBeEmpty();
    }
}
