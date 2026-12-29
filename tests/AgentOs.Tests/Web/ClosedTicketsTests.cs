// A stopped task whose ticket a person closed: Merged when they merged its pull request, else Closed, and left for the next
// pass when the pull request can't be read.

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

public sealed class ClosedTicketsTests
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
        BoardTaskService.RepoDescriptor(new() { Id = Guid.NewGuid(), TenantId = Tenant, Kind = SourceProviderKind.GitHub, CredentialRef = "c" }, Tenant, r.Owner, r.Repo, r.DefaultBranch, "pat");

    private void State(int pr, PrState state) => _prs.GetStateAsync(Arg.Any<WorkspaceDescriptor>(), pr, Arg.Any<CancellationToken>()).Returns(state);

    private Task<string?> Settle(params IReadOnlyList<SessionRepoEntity> repos) =>
        ClosedTickets.SettleAsync(_prs, _sessions, _task, repos, Describe, CancellationToken.None);

    [Fact]
    public async Task Settle_PullRequestMergedByAPerson_TheTaskIsMerged()
    {
        var repo = Repo(207);
        State(207, PrState.Merged);

        (await Settle(repo)).ShouldBe("#205 is done: a person merged PR #207.");

        await _sessions.Received(1).UpdateRepoRunResultAsync(Tenant, repo.Id, "Merged", repo.BranchName, repo.PrUrl, null, Arg.Any<CancellationToken>());
        await _sessions.Received(1).RecomputeSessionStatusForTenantAsync(Tenant, _task.Id, Arg.Any<CancellationToken>());
        await _sessions.DidNotReceiveWithAnyArgs().UpdateRunResultAsync(default!, default, default!, default, default, default);
    }

    [Theory]
    [InlineData(PrState.Open)]     // left open: closing a person's pull request isn't Autopilot's call
    [InlineData(PrState.Closed)]
    public async Task Settle_TicketClosedWithoutTheMerge_TheTaskIsClosed(PrState state)
    {
        var repo = Repo(207);
        State(207, state);

        (await Settle(repo)).ShouldBe("Closed the task for #205: its ticket is closed.");

        await _sessions.Received(1).UpdateRepoRunResultAsync(Tenant, repo.Id, "Closed", repo.BranchName, repo.PrUrl, null, Arg.Any<CancellationToken>());
        await _sessions.Received(1).UpdateRunResultAsync(Tenant, _task.Id, "Closed", _task.PrUrl, null, Arg.Any<CancellationToken>());
        await _prs.DidNotReceiveWithAnyArgs().CloseAsync(default!, default, default!, default);
    }

    [Fact]
    public async Task Settle_ATaskThatNeverProposedAChange_IsClosed()
    {
        (await Settle(Repo(null, "Failed"))).ShouldBe("Closed the task for #205: its ticket is closed.");
        await _prs.DidNotReceiveWithAnyArgs().GetStateAsync(default!, default, default);
    }

    [Fact]
    public async Task Settle_OneOfTwoRepositoriesMerged_KeepsTheMergedOne_AndClosesTheTask()
    {
        var merged = Repo(207);
        var open = Repo(8, name: "other");
        State(207, PrState.Merged);
        State(8, PrState.Open);

        (await Settle(merged, open)).ShouldBe("Closed the task for #205: its ticket is closed.");

        await _sessions.Received(1).UpdateRepoRunResultAsync(Tenant, merged.Id, "Merged", merged.BranchName, merged.PrUrl, null, Arg.Any<CancellationToken>());
        await _sessions.Received(1).UpdateRepoRunResultAsync(Tenant, open.Id, "Closed", open.BranchName, open.PrUrl, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Settle_StateUnknown_ChangesNothing_SoTheNextPassTriesAgain()
    {
        State(207, PrState.Unknown);

        (await Settle(Repo(207))).ShouldBeNull();

        await _sessions.DidNotReceiveWithAnyArgs().UpdateRepoRunResultAsync(default!, default, default!, default, default, default, default);
        await _sessions.DidNotReceiveWithAnyArgs().UpdateRunResultAsync(default!, default, default!, default, default, default);
    }
}
