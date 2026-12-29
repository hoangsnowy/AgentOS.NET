// A stopped task (Blocked or Failed) a person finished: Merged when they merged its pull request, Closed when they closed the
// ticket instead, and left alone when only a part is done or nothing can be read.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Workspaces;
using AgentOs.Modules.Sessions.Persistence;
using AgentOs.Modules.Sessions.Persistence.Entities;
using AgentOs.Web.Services.BoardTasks;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed class StoppedTasksTests
{
    private const string Tenant = "t";

    private readonly IPrCreationService _prs = Substitute.For<IPrCreationService>();
    private readonly ISessionRepository _sessions = Substitute.For<ISessionRepository>();
    private readonly RemoteSessionEntity _task = new() { Id = Guid.NewGuid(), TenantId = Tenant, IssueNumber = 205, Status = "Blocked", PrUrl = "https://github.com/o/r/pull/207" };

    private SessionRepoEntity Repo(int? pr, string status = "Blocked", string name = "r") => new()
    {
        Id = Guid.NewGuid(), TenantId = Tenant, SessionId = _task.Id, Owner = "o", Repo = name, Status = status, DefaultBranch = "main",
        BranchName = "issue-205-ai-fix", PrUrl = pr is { } n ? $"https://github.com/o/{name}/pull/{n}" : null, Error = "still open requests",
    };

    private static WorkspaceDescriptor Describe(SessionRepoEntity r) =>
        new(r.Id, Tenant, SourceProviderKind.GitHub, r.Owner, r.Repo, null, "main", "token");

    private void State(int pr, PrState state) => _prs.GetStateAsync(Arg.Any<WorkspaceDescriptor>(), pr, Arg.Any<CancellationToken>()).Returns(state);

    private Task<StoppedTaskOutcome?> Settle(bool ticketClosed, params IReadOnlyList<SessionRepoEntity> repos) =>
        StoppedTasks.SettleAsync(_prs, _sessions, _task, repos, ticketClosed, Describe, CancellationToken.None);

    private async Task NothingWritten()
    {
        await _sessions.DidNotReceiveWithAnyArgs().UpdateRepoRunResultAsync(default!, default, default!, default, default, default, default);
        await _sessions.DidNotReceiveWithAnyArgs().UpdateRunResultAsync(default!, default, default!, default, default, default);
        await _sessions.DidNotReceiveWithAnyArgs().RecomputeSessionStatusForTenantAsync(default!, default, default);
    }

    // The ticket may still be open: a Jira ticket nobody moved, or a pull request merged into another branch.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Settle_PullRequestMergedByAPerson_TheTaskIsMerged(bool ticketClosed)
    {
        var repo = Repo(207);
        State(207, PrState.Merged);

        (await Settle(ticketClosed, repo)).ShouldBe(new StoppedTaskOutcome("#205 is done: PR #207 was merged outside Autopilot.", true));

        await _sessions.Received(1).UpdateRepoRunResultAsync(Tenant, repo.Id, "Merged", repo.BranchName, repo.PrUrl, null, Arg.Any<CancellationToken>());
        await _sessions.Received(1).RecomputeSessionStatusForTenantAsync(Tenant, _task.Id, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(PrState.Open)]     // left open: closing a person's pull request isn't Autopilot's call
    [InlineData(PrState.Closed)]
    public async Task Settle_TicketClosedWithoutTheMerge_TheTaskIsClosed(PrState state)
    {
        var repo = Repo(207);
        State(207, state);

        (await Settle(true, repo)).ShouldBe(new StoppedTaskOutcome("Closed the task for #205: its ticket is closed.", false));

        await _sessions.Received(1).UpdateRepoRunResultAsync(Tenant, repo.Id, "Closed", repo.BranchName, repo.PrUrl, null, Arg.Any<CancellationToken>());
        await _sessions.Received(1).UpdateRunResultAsync(Tenant, _task.Id, "Closed", _task.PrUrl, null, Arg.Any<CancellationToken>());
        await _prs.DidNotReceiveWithAnyArgs().CloseAsync(default!, default, default!, default);
    }

    [Theory]
    [InlineData(PrState.Open)]
    [InlineData(PrState.Closed)]
    public async Task Settle_TicketStillOpen_WaitsForAPerson(PrState state)
    {
        State(207, state);

        (await Settle(false, Repo(207))).ShouldBeNull();

        await NothingWritten();
    }

    [Fact]
    public async Task Settle_ATaskThatNeverProposedAChange_IsClosedWithItsTicket_AndNeverAsksGitHub()
    {
        (await Settle(false, Repo(null, "Failed"))).ShouldBeNull();
        await NothingWritten();
        (await Settle(true, Repo(null, "Failed"))).ShouldNotBeNull().Merged.ShouldBeFalse();
        await _prs.DidNotReceiveWithAnyArgs().GetStateAsync(default!, default, default);
    }

    // "Closes #205" of the first merged pull request closes the ticket while the other repository's change is still blocked:
    // closing the task would hide the unfinished half.
    [Theory]
    [InlineData("Merged")]
    [InlineData("Blocked")]
    public async Task Settle_OneOfTwoRepositoriesMerged_LeavesTheTaskAsItIs(string firstStatus)
    {
        State(207, PrState.Merged);
        State(8, PrState.Open);

        (await Settle(true, Repo(207, firstStatus), Repo(8, name: "other"))).ShouldBeNull();

        await NothingWritten();
    }

    [Fact]
    public async Task Settle_StateUnknown_ChangesNothing_SoALaterPassTriesAgain()
    {
        State(207, PrState.Unknown);

        (await Settle(true, Repo(207))).ShouldBeNull();

        await NothingWritten();
    }
}
