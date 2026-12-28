// VNChess #94 (2026-12-06): the maintainer closed pull request #99, then asked the AI again. The request counted as a
// follow-up, so the AI pushed to the closed pull request's branch and the Reviewer commented there. A closed pull request
// is refused, not waiting: the AI starts over on a new branch, and Autopilot doesn't go on with it by itself.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Memory;
using AgentOs.Domain.Pipeline;
using AgentOs.Domain.Sessions;
using AgentOs.Domain.Workspaces;
using AgentOs.Modules.AppConfig;
using AgentOs.Modules.Pipeline.Pipeline;
using AgentOs.Modules.Sessions.Persistence;
using AgentOs.Modules.Sessions.Persistence.Entities;
using AgentOs.Modules.Sessions.Persistence.Repositories;
using AgentOs.Modules.Workspaces.Persistence;
using AgentOs.Modules.Workspaces.Persistence.Entities;
using AgentOs.Web.Services;
using AgentOs.Web.Services.BoardTasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed class ClosedPullRequestTests
{
    private const string Tenant = "t1";
    private static readonly Guid Board = Guid.NewGuid();
    private static readonly Guid Task94 = Guid.NewGuid();

    private readonly ISessionRepository _sessions = Substitute.For<ISessionRepository>();
    private readonly IPrCreationService _prs = Substitute.For<IPrCreationService>();
    private readonly ISessionRunFeed _feed = Substitute.For<ISessionRunFeed>();

    private static SessionRepoEntity Repo(string status = "Rejected", string? pr = "https://github.com/o/r/pull/99") =>
        new() { Id = Guid.NewGuid(), TenantId = Tenant, SessionId = Task94, Owner = "o", Repo = "r", DefaultBranch = "main", Status = status, BranchName = "issue-94-ai-fix-2", PrUrl = pr, Error = "- AC 3 fails" };

    private void PullRequestIs(PrState state) =>
        _prs.GetStateAsync(Arg.Any<WorkspaceDescriptor>(), 99, Arg.Any<CancellationToken>()).Returns(state);

    /// <summary>Ask the AI for a change on a task that already has a pull request; returns what the Coding agent was sent.</summary>
    private async Task<WorkRepo> AskForChangesAsync(SessionRepoEntity repo)
    {
        IssueWorkRequest? sent = null;
        var agent = Substitute.For<IIssueWorkAgent>();
        agent.RunAsync(Arg.Do<IssueWorkRequest>(r => sent = r), Arg.Any<CancellationToken>())
            .Returns(new IssueWorkResult(false, [new RepoWorkOutcome(repo.Id, false, "o", "r", "x", "", "stop here")], null));
        var boards = Substitute.For<IWorkspaceRepository>();
        boards.GetForTenantAsync(Tenant, Board, Arg.Any<CancellationToken>())
            .Returns(new WorkspaceEntity { Id = Board, TenantId = Tenant, Kind = SourceProviderKind.GitHub, CredentialRef = "c" });
        var config = Substitute.For<IAppConfigStore>();
        config.GetForTenantAsync(Tenant, "c", Arg.Any<CancellationToken>()).Returns("token");
        _sessions.ListForTenantAsync(Tenant, Arg.Any<CancellationToken>()).Returns(
            [new RemoteSessionEntity { Id = Task94, TenantId = Tenant, WorkspaceId = Board, MemberUserId = "u1", IssueNumber = 94, Title = "#94 x", Status = "Blocked" }]);
        _sessions.ListReposForTenantAsync(Tenant, Task94, Arg.Any<CancellationToken>()).Returns([repo]);
        // The branches of the two earlier attempts are still on the remote.
        _prs.BranchExistsAsync(Arg.Any<WorkspaceDescriptor>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<string>(1) is "issue-94-ai-fix" or "issue-94-ai-fix-2");
        await using var services = new ServiceCollection().AddSingleton(_sessions).AddSingleton(boards).AddSingleton(config).AddSingleton(_prs)
            .AddSingleton(agent).AddSingleton<IMemoryStore>(new NullMemoryStore()).BuildServiceProvider();
        var service = new BoardTaskService(services.GetRequiredService<IServiceScopeFactory>(), _feed, new TaskStopRegistry(), Options.Create(new PipelineOptions()));

        var run = await service.BeginStartAsync(Tenant, Task94, "Upgrade to .NET 11 instead.");
        run.Status.ShouldBe(TaskStart.Started);
        await run.Completion;
        sent.ShouldNotBeNull().ChangeRequest.ShouldBe("Upgrade to .NET 11 instead.");   // the request itself always reaches the agent
        return sent.Repos.ShouldHaveSingleItem();
    }

    private IEnumerable<string> FeedLines() => _feed.ReceivedCalls().Select(c => c.GetArguments()[0]).OfType<SessionRunEvent>().Select(e => e.Message);

    [Theory]
    [InlineData("Rejected")]
    [InlineData("Blocked")]
    [InlineData("Failed")]
    public async Task AskForChanges_OnAClosedPullRequest_StartsOverOnANewBranch(string status)
    {
        PullRequestIs(PrState.Closed);

        var work = await AskForChangesAsync(Repo(status));

        work.ExistingBranch.ShouldBeNull();
        work.NewBranch.ShouldBe("issue-94-ai-fix-3");
        FeedLines().ShouldContain(m => m.Contains("#99 was closed", StringComparison.Ordinal) && m.Contains("new branch", StringComparison.Ordinal));
        // The failed run doesn't bring the closed pull request back.
        await _sessions.DidNotReceive().UpdateRepoRunResultAsync(Tenant, Arg.Any<Guid>(), Arg.Is<string>(s => s != "Pending"), Arg.Any<string?>(),
            Arg.Is<string?>(url => url != null), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    // Open: the ordinary follow-up. Unknown: a network failure must not throw away an open change.
    [Theory]
    [InlineData(PrState.Open)]
    [InlineData(PrState.Unknown)]
    public async Task AskForChanges_OnAnOpenPullRequest_ContinuesOnItsBranch(PrState state)
    {
        PullRequestIs(state);

        (await AskForChangesAsync(Repo())).ExistingBranch.ShouldBe("issue-94-ai-fix-2");

        FeedLines().ShouldNotContain(m => m.Contains("was closed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Forget_OnlyTheClosedOnes_InATaskOverSeveralRepositories()
    {
        var closed = Repo();
        var open = Repo(pr: "https://github.com/o/r/pull/7");
        var fresh = Repo("Pending", pr: null);
        PullRequestIs(PrState.Closed);
        _prs.GetStateAsync(Arg.Any<WorkspaceDescriptor>(), 7, Arg.Any<CancellationToken>()).Returns(PrState.Open);

        var numbers = await ClosedPullRequests.ForgetAsync(_prs, _sessions, Tenant, [closed, open, fresh],
            r => new WorkspaceDescriptor(r.Id, Tenant, SourceProviderKind.GitHub, r.Owner, r.Repo, null, "main", "token"), CancellationToken.None);

        numbers.ShouldBe([99]);
        (closed.PrUrl, closed.BranchName, closed.Status, closed.Error).ShouldBe((null, null, "Pending", null));
        open.PrUrl.ShouldNotBeNull();
        await _sessions.Received(1).UpdateRepoRunResultAsync(Tenant, closed.Id, "Pending", null, null, null, Arg.Any<CancellationToken>());
        await _sessions.DidNotReceive().UpdateRepoRunResultAsync(Tenant, open.Id, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    // Autopilot's pass over a finished task: it stops there, and the ticket says why (the repository rolls the status up).
    [Theory]
    [InlineData(false, "Blocked", "It needs you")]
    [InlineData(true, "Closed", "a newer one took over")]
    public async Task Settle_StopsTheTask_OrClosesASupersededOne(bool newerTask, string status, string line)
    {
        var options = new DbContextOptionsBuilder<SessionsDbContext>().UseInMemoryDatabase($"closed-pr-{Guid.NewGuid()}").Options;
        await using var db = new SessionsDbContext(options);
        var at = DateTimeOffset.UtcNow;
        var task = new RemoteSessionEntity { Id = Task94, TenantId = Tenant, WorkspaceId = Board, IssueNumber = 94, RepoOwner = "o", RepoName = "r", Title = "#94 x", Status = "Done", CreatedAtUtc = at.AddDays(-3), PrUrl = "https://github.com/o/r/pull/99" };
        var newer = new RemoteSessionEntity { Id = Guid.NewGuid(), TenantId = Tenant, WorkspaceId = Board, IssueNumber = 94, RepoOwner = "o", RepoName = "r", Title = "#94 x", Status = "Running", CreatedAtUtc = at };
        var repo = Repo("Reviewed");
        db.Sessions.Add(task);
        db.SessionRepos.Add(repo);
        await db.SaveChangesAsync();
        var tenant = Substitute.For<AgentOs.SharedKernel.Identity.ITenantContext>();
        tenant.TenantId.Returns(Tenant);
        var sessions = new SessionRepository(db, tenant);

        var said = await ClosedPullRequests.SettleAsync(sessions, task, repo, 99, newerTask ? [task, newer] : [task], CancellationToken.None);

        said.ShouldContain(line);
        var stored = await db.Sessions.IgnoreQueryFilters().SingleAsync();
        stored.Status.ShouldBe(status);
        if (newerTask) { stored.Error.ShouldBeNull(); }
        else { stored.Error.ShouldBe(ClosedPullRequests.BlockedReason(99)); }
        stored.PrUrl.ShouldNotBeNull();   // still linked: a person can reopen it
    }

    [Fact]
    public void IsSuperseded_OnlyByANewerLiveTaskForTheSameTicketAndRepository()
    {
        var at = DateTimeOffset.UtcNow;
        RemoteSessionEntity Task(int? issue, int hours, string status = "Done", string repo = "r") =>
            new() { Id = Guid.NewGuid(), TenantId = Tenant, WorkspaceId = Board, IssueNumber = issue, RepoOwner = "o", RepoName = repo, Status = status, CreatedAtUtc = at.AddHours(hours) };
        var task = Task(94, 0);

        ClosedPullRequests.IsSuperseded(task, [task, Task(94, 1, "Running", "R")]).ShouldBeTrue();
        ClosedPullRequests.IsSuperseded(task, [task]).ShouldBeFalse();
        ClosedPullRequests.IsSuperseded(task, [task, Task(94, -1)]).ShouldBeFalse();           // an older one
        ClosedPullRequests.IsSuperseded(task, [task, Task(94, 1, "Closed")]).ShouldBeFalse();  // given up as well
        ClosedPullRequests.IsSuperseded(task, [task, Task(95, 1)]).ShouldBeFalse();
        ClosedPullRequests.IsSuperseded(task, [task, Task(94, 1, repo: "other")]).ShouldBeFalse();
        ClosedPullRequests.IsSuperseded(Task(null, 0), [Task(null, 1)]).ShouldBeFalse();
    }

    [Fact]
    public void BlockedReason_SaysWhatHappened_AndBothWaysOn()
    {
        var reason = ClosedPullRequests.BlockedReason(99);

        reason.ShouldContain("#99 was closed without merging");
        reason.ShouldContain("Ask for changes");
        reason.ShouldContain("reopen it first");
    }
}
