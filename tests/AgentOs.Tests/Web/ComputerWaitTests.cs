// Autopilot and a computer that isn't connected: what waits, what goes on, what is said — as pure rules, and as whole passes
// over a board with the real task store (only the source control, the computer and the Coding agent are fakes).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Configuration;
using AgentOs.Domain.Memory;
using AgentOs.Domain.Pipeline;
using AgentOs.Domain.Sessions;
using AgentOs.Domain.Workspaces;
using AgentOs.Modules.AppConfig;
using AgentOs.Modules.Integration;
using AgentOs.Modules.Pipeline.Agents;
using AgentOs.Modules.Pipeline.Persistence;
using AgentOs.Modules.Pipeline.Pipeline;
using AgentOs.Modules.RemoteAgent;
using AgentOs.Modules.Sessions.Persistence;
using AgentOs.Modules.Sessions.Persistence.Entities;
using AgentOs.Modules.Sessions.Persistence.Repositories;
using AgentOs.Modules.Workspaces.Persistence;
using AgentOs.Modules.Workspaces.Persistence.Entities;
using AgentOs.SharedKernel.Identity;
using AgentOs.Web.Services;
using AgentOs.Web.Services.Approvals;
using AgentOs.Web.Services.BoardTasks;
using AgentOs.Web.Services.Orchestration;
using AgentOs.Web.Services.Preview;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Web;

public sealed class ComputerWaitTests : IAsyncDisposable
{
    private const string Tenant = "t1";
    private const string Member = "u1";
    private const string NoRunner = "LLM call failed: No remote dev runner connected for you. Register a runner (POST /runners), start the AgentOS.NET remote agent";

    // ── The rules ──

    [Fact]
    public void Observe_LogsOnceWhenTheWaitStarts_AndOnceWhenTheComputerIsBack()
    {
        var wait = new ComputerWait();
        var board = Guid.NewGuid();

        wait.Observe(board, waits: false, connected: true).ShouldBeNull();
        wait.Observe(board, waits: true, connected: false).ShouldBe(ComputerWait.Sentence);
        wait.IsWaiting(board).ShouldBeTrue();
        wait.Observe(board, waits: true, connected: false).ShouldBeNull();   // every later pass
        wait.Observe(board, waits: false, connected: true).ShouldBe(ComputerWait.Back);
        wait.IsWaiting(board).ShouldBeFalse();
        wait.Observe(board, waits: false, connected: true).ShouldBeNull();
    }

    // Work that comes and goes while the computer stays away, or a pass that couldn't read the board: not a new wait.
    [Fact]
    public void Observe_WorkComesAndGoes_WhileTheComputerIsAway_SaysItOnce()
    {
        var wait = new ComputerWait();
        var board = Guid.NewGuid();
        wait.Observe(board, waits: true, connected: false).ShouldNotBeNull();

        wait.Observe(board, waits: false, connected: false).ShouldBeNull();
        wait.IsWaiting(board).ShouldBeFalse();
        wait.Observe(board, waits: true, connected: false).ShouldBeNull();
        wait.IsWaiting(board).ShouldBeTrue();
        wait.Hide(board);
        wait.IsWaiting(board).ShouldBeFalse();
        wait.Observe(board, waits: false, connected: true).ShouldBe(ComputerWait.Back);
    }

    [Fact]
    public void WithComputer_HoldsEveryAgentRunWithoutOne_AndLetsMergesGoOn()
    {
        var away = Guid.NewGuid();
        var here = Guid.NewGuid();
        AutopilotAction[] picked =
        [
            new AutopilotAction.Merge(away, 1, Guid.NewGuid(), 11, "merge"),
            new AutopilotAction.UpdateBranch(away, 2, Guid.NewGuid(), 12, "update"),
            new AutopilotAction.NeedsPerson(away, 3, "why", "ask"),
            new AutopilotAction.StartTicket(4, "start"),
            new AutopilotAction.FixChecks(away, 5, "red", 1, "fix away"),
            new AutopilotAction.FixChecks(here, 6, "red", 1, "fix here"),
        ];

        // The board member's computer is away; a colleague's, whose task #6 is, is there.
        AutopilotPlanner.WithComputer(picked, task => task == here).Select(a => a.Why).ShouldBe(["merge", "update", "ask", "fix here"]);
    }

    [Fact]
    public void WaitsForComputer_CountsWorkNoSlotIsFreeFor_AndChangesWaitingForReview()
    {
        PlanTicket ready = new(1, true, true, 1, [], false);
        PlanTask Running(int n) => new(Guid.NewGuid(), n, "Running", [], 0);
        var review = new PlanTask(Guid.NewGuid(), 9, "Done", [new PlanChange(Guid.NewGuid(), 29, PrChecksState.Passed, null, Review: ChangeReview.NotReviewed)], 0);
        bool Waits(IReadOnlyList<PlanTicket> tickets, params PlanTask[] tasks) =>
            AutopilotPlanner.WaitsForComputer(AutopilotMode.Build, tickets, tasks, AutopilotLimits.Default, _ => false);

        Waits([ready], Running(7), Running(8)).ShouldBeTrue();
        Waits([], review).ShouldBeTrue();
        Waits([], Running(7)).ShouldBeFalse();
        AutopilotPlanner.WaitsForComputer(AutopilotMode.Build, [ready], [], AutopilotLimits.Default, _ => true).ShouldBeFalse();
    }

    [Theory]
    [InlineData(NoRunner, true)]
    [InlineData("No paired runner connected for member 'u1' in tenant 't1'.", true)]
    [InlineData(ComputerWait.CutShort, true)]
    [InlineData("Tests failed: expected 'No remote dev runner connected' in the log", false)]   // a run that did happen quotes it
    [InlineData("error CS1002: ; expected", false)]
    [InlineData(null, false)]
    public void IsOfflineComputer_OnlyTheTransportsOwnError(string? error, bool expected) => TaskFailure.IsOfflineComputer(error).ShouldBe(expected);

    // ── Whole passes ──

    private readonly DbContextOptions<SessionsDbContext> _db = new DbContextOptionsBuilder<SessionsDbContext>().UseInMemoryDatabase($"computer-{Guid.NewGuid()}").Options;
    private readonly IPrCreationService _prs = Substitute.For<IPrCreationService>();
    private readonly IRemoteAgentBroker _broker = Substitute.For<IRemoteAgentBroker>();
    private readonly IIssueWorkAgent _agent = Substitute.For<IIssueWorkAgent>();
    private readonly List<BoardTicket> _tickets = [];
    private readonly List<string> _log = [];
    private readonly ComputerWait _computers = new();
    private readonly WorkspaceEntity _board = new()
    {
        Id = Guid.NewGuid(), TenantId = Tenant, Name = "Shop", Kind = SourceProviderKind.GitHub, CredentialRef = "c", Autopilot = "Build", AutopilotUserId = Member,
    };
    private ServiceProvider? _services;
    private ProjectOrchestrator? _orchestrator;
    private bool _connected;

    public async ValueTask DisposeAsync()
    {
        _orchestrator?.Dispose();
        if (_services is not null) { await _services.DisposeAsync(); }
    }

    private ISessionRepository Tasks => _services!.GetRequiredService<ISessionRepository>();

    private ProjectOrchestrator Orchestrator()
    {
        if (_orchestrator is not null) { return _orchestrator; }
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(Tenant);
        var boards = Substitute.For<IWorkspaceRepository>();
        boards.GetForTenantAsync(Tenant, _board.Id, Arg.Any<CancellationToken>()).Returns(_board);
        boards.ListReposForTenantAsync(Tenant, _board.Id, Arg.Any<CancellationToken>()).Returns([]);
        boards.When(b => b.AddAutopilotEventAsync(Tenant, _board.Id, Arg.Any<string>(), Arg.Any<CancellationToken>())).Do(c => { lock (_log) { _log.Add(c.ArgAt<string>(2)); } });
        var config = Substitute.For<IAppConfigStore>();
        config.GetForTenantAsync(Tenant, "c", Arg.Any<CancellationToken>()).Returns("token");
        var settings = Substitute.For<ISettings>();
        settings.GetAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(c => new SettingValue(c.ArgAt<string>(0) switch
        {
            AutopilotSettings.DecidedByKey => AutopilotSettings.Rules,
            AutopilotSettings.TicketEngineKey => AutopilotSettings.StepByStep,
            _ => null,
        }, SettingSource.Default));
        var tickets = Substitute.For<IBoardTicketService>();
        tickets.ListTicketsAsync(Arg.Any<BoardDescriptor>(), Arg.Any<CancellationToken>()).Returns(_ => new BoardTickets([.. _tickets]));
        var provider = Substitute.For<ISourceProvider>();
        provider.ReadTicketAsync(Arg.Any<WorkspaceDescriptor>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new TicketContent("Do it.", []));
        var resolver = Substitute.For<ISourceProviderResolver>();
        resolver.TryResolve(SourceProviderKind.GitHub, out Arg.Any<ISourceProvider?>()).Returns(c => { c[1] = provider; return true; });
        // A started run stays under way: these tests look at what a pass decides, not at the run.
        _agent.RunAsync(Arg.Any<IssueWorkRequest>(), Arg.Any<CancellationToken>()).Returns(new TaskCompletionSource<IssueWorkResult>().Task);
        _broker.HasRunnerFor(Arg.Any<RunnerTarget>()).Returns(c => _connected && c.Arg<RunnerTarget>() == new RunnerTarget(Tenant, Member));
        _services = new ServiceCollection().AddSingleton<ISessionRepository>(new StoredTasks(_db, tenant)).AddSingleton(boards).AddSingleton(config)
            .AddSingleton(settings).AddSingleton(tickets).AddSingleton(resolver).AddSingleton(_prs).AddSingleton(_agent)
            .AddSingleton(Substitute.For<ITicketFlowStore>()).AddSingleton<IMemoryStore>(new NullMemoryStore()).BuildServiceProvider();
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        var stops = new TaskStopRegistry();
        var tasks = new BoardTaskService(scopes, Substitute.For<ISessionRunFeed>(), stops, Options.Create(new PipelineOptions()));
        var log = new OrchestratorLog(scopes, NullLogger<OrchestratorLog>.Instance);
        var retrospectives = new RetrospectiveService(scopes, tasks, log, NullLogger<RetrospectiveService>.Instance);
        var limits = Substitute.For<IPlanLimits>();
        limits.Current(Arg.Any<string>(), Arg.Any<string>()).Returns((PlanLimitHold?)null);
        _orchestrator = new ProjectOrchestrator(scopes, tasks, stops, _broker, log, NullLogger<ProjectOrchestrator>.Instance,
            new PreviewService(Substitute.For<IRunnerPreviewBroker>(), scopes),
            new TicketWorkflowRunner(scopes, tasks, log, NullLogger<TicketWorkflowRunner>.Instance, retrospectives, limits, _broker),
            retrospectives, limits, new TicketFlowService(scopes, NullLogger<TicketFlowService>.Instance), _computers,
            new ApprovalGateService(scopes, TimeProvider.System, NullLogger<ApprovalGateService>.Instance));
        return _orchestrator;
    }

    private Task<IReadOnlyList<AutopilotAction>> Pass(bool connected)
    {
        var orchestrator = Orchestrator();
        _connected = connected;
        return orchestrator.StepAsync(_board);
    }

    private void Ticket(int number, bool open = true) => _tickets.Add(new BoardTicket($"i{number}", number, $"Ticket {number}", open ? "OPEN" : "CLOSED",
        BoardTicketKind.Issue, "o", "r", $"https://github.com/o/r/issues/{number}", [StandardLabels.AiReady], null, null));

    private async Task<Guid> Task(int number, string status, string? error = null, int? pr = null, string? repoStatus = null, string member = Member, int daysAgo = 0)
    {
        _ = Orchestrator();
        var task = new RemoteSessionEntity
        {
            Id = Guid.NewGuid(), TenantId = Tenant, WorkspaceId = _board.Id, MemberUserId = member, Title = $"#{number}", Status = status, IssueNumber = number,
            RepoOwner = "o", RepoName = "r", RepoDefaultBranch = "main", TicketKind = "Issue", Brain = "Quick", RunOnMachine = true, TicketFlowVersion = 0,
            CreatedAtUtc = DateTimeOffset.UtcNow.AddDays(-daysAgo),
        };
        await Tasks.AddForTenantAsync(task);
        await Tasks.AddRepoForTenantAsync(new SessionRepoEntity
        {
            Id = Guid.NewGuid(), TenantId = Tenant, SessionId = task.Id, Owner = "o", Repo = "r", DefaultBranch = "main", Status = repoStatus ?? status, Error = error,
            BranchName = pr is null ? null : $"issue-{number}-ai-fix", PrUrl = pr is null ? null : $"https://github.com/o/r/pull/{pr}",
        });
        return task.Id;
    }

    private async Task<(RemoteSessionEntity Task, SessionRepoEntity Repo)> Read(Guid id) =>
        ((await Tasks.ListForTenantAsync(Tenant)).Single(s => s.Id == id), (await Tasks.ListReposForTenantAsync(Tenant, id)).Single());

    private async Task<List<string>> Log()
    {
        _ = Orchestrator();
        await System.Threading.Tasks.Task.Yield();
        lock (_log) { return [.. _log]; }
    }

    [Fact]
    public async Task Pass_NoComputer_StartsNoTicket_SaysSoOnce_ThenStartsItWhenTheComputerIsBack()
    {
        Ticket(125);

        (await Pass(connected: false)).ShouldBeEmpty();
        (await Pass(connected: false)).ShouldBeEmpty();

        (await Tasks.ListForTenantAsync(Tenant)).ShouldBeEmpty();
        _computers.IsWaiting(_board.Id).ShouldBeTrue();
        (await Log()).ShouldBe([ComputerWait.Sentence]);

        (await Pass(connected: true)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.StartTicket>().Number.ShouldBe(125);
        (await Tasks.ListForTenantAsync(Tenant)).ShouldHaveSingleItem().RunOnMachine.ShouldBeTrue();
        _computers.IsWaiting(_board.Id).ShouldBeFalse();
        (await Log()).ShouldContain(ComputerWait.Back);
    }

    [Fact]
    public async Task Pass_ARunThatFoundNoComputer_ResumesOnceItIsBack_WithoutAFixRound()
    {
        Ticket(125);
        var id = await Task(125, "Failed", NoRunner);

        (await Pass(connected: false)).ShouldBeEmpty();
        _computers.IsWaiting(_board.Id).ShouldBeTrue();

        (await Pass(connected: true)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.ResumeTask>().IssueNumber.ShouldBe(125);
        (await Read(id)).Task.FixRounds.ShouldBe(0);
    }

    // The Board lets a person start the ticket again; the old attempt must not start next to it.
    [Fact]
    public async Task Pass_AnOlderAttempt_IsNotResumedNextToANewerOne_NorForAClosedTicket()
    {
        Ticket(125);
        await Task(125, "Failed", NoRunner, daysAgo: 2);
        await Task(125, "Blocked", "needs a person");
        Ticket(90, open: false);
        var closed = await Task(90, "Failed", NoRunner);

        (await Pass(connected: true)).OfType<AutopilotAction.ResumeTask>().ShouldBeEmpty();
        (await Read(closed)).Task.Status.ShouldBe("Closed");
    }

    // Cut short by a server restart while the computer is away: it must not stay "Working" for good.
    [Fact]
    public async Task Pass_AnOrphanWithoutItsComputer_IsMarked_AndGoesOnWhenItIsBack()
    {
        Ticket(125);
        var id = await Task(125, "Running", repoStatus: "Pending");

        await Pass(connected: false);
        await Pass(connected: false);   // the second look: nothing runs it here

        var (task, repo) = await Read(id);
        task.Status.ShouldBe("Failed");
        repo.Error.ShouldBe(ComputerWait.CutShort);
        TaskFailure.Explain(repo.Error)!.Kind.ShouldBe("computer-offline");   // the Board's card says what to do
        _computers.IsWaiting(_board.Id).ShouldBeTrue();
        (await Pass(connected: true)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.ResumeTask>();
    }

    [Fact]
    public async Task Pass_AStoppedTaskWhosePullRequestAPersonMerged_IsMerged()
    {
        Ticket(205);
        var id = await Task(205, "Blocked", "open requests", pr: 207);
        _prs.GetStateAsync(Arg.Any<WorkspaceDescriptor>(), 207, Arg.Any<CancellationToken>()).Returns(PrState.Merged);

        await Pass(connected: false);

        (await Read(id)).Task.Status.ShouldBe("Merged");
        (await Log()).ShouldContain("#205 is done: PR #207 was merged outside Autopilot.");
    }

    // The computer went away between the decision and the run: the change request never ran, so it costs nothing and the
    // findings it was about are still there for the next time.
    [Fact]
    public async Task AskForChanges_ComputerGone_GivesTheRoundBack_AndKeepsTheFindings()
    {
        var id = await Task(125, "Done", "- Viewer.tsx:42: off-by-one", pr: 238, repoStatus: "ChangesRequested");
        var repo = (await Read(id)).Repo;
        _agent.RunAsync(Arg.Any<IssueWorkRequest>(), Arg.Any<CancellationToken>())
            .Returns(new IssueWorkResult(false, [new RepoWorkOutcome(repo.Id, false, "o", "r", "", "", NoRunner)], null));
        _prs.GetStateAsync(Arg.Any<WorkspaceDescriptor>(), 238, Arg.Any<CancellationToken>()).Returns(PrState.Open);
        var tasks = new BoardTaskService(_services!.GetRequiredService<IServiceScopeFactory>(), Substitute.For<ISessionRunFeed>(), new TaskStopRegistry(), Options.Create(new PipelineOptions()));

        var run = await tasks.BeginStartAsync(Tenant, id, "Fix the off-by-one.");
        await run.Completion;

        var (task, after) = await Read(id);
        task.FixRounds.ShouldBe(0);
        task.Status.ShouldBe("Done");
        (after.Status, after.Error, after.PrUrl).ShouldBe(("ChangesRequested", "- Viewer.tsx:42: off-by-one", "https://github.com/o/r/pull/238"));
    }

    /// <summary>The real task store over an in-memory database, a context per call (a pass and a run work side by side). Only the
    /// lists that are raw Postgres reads are answered here.</summary>
    private sealed class StoredTasks(DbContextOptions<SessionsDbContext> options, ITenantContext tenant) : ISessionRepository
    {
        private async Task<T> With<T>(Func<SessionRepository, Task<T>> call)
        {
            await using var db = new SessionsDbContext(options);
            return await call(new SessionRepository(db, tenant));
        }

        private async Task With(Func<SessionRepository, Task> call)
        {
            await using var db = new SessionsDbContext(options);
            await call(new SessionRepository(db, tenant));
        }

        public async Task<IReadOnlyList<RemoteSessionEntity>> ListForTenantAsync(string tenantId, CancellationToken ct = default)
        {
            await using var db = new SessionsDbContext(options);
            return await db.Sessions.IgnoreQueryFilters().AsNoTracking().Where(s => s.TenantId == tenantId).ToListAsync(ct);
        }

        public async Task<IReadOnlyList<SessionRepoEntity>> ListAllReposForTenantAsync(string tenantId, CancellationToken ct = default)
        {
            await using var db = new SessionsDbContext(options);
            return await db.SessionRepos.IgnoreQueryFilters().AsNoTracking().Where(r => r.TenantId == tenantId).ToListAsync(ct);
        }

        public Task<IReadOnlyList<RemoteSessionEntity>> ListAsync(int limit, int offset, CancellationToken ct) => throw new NotSupportedException();
        public Task<RemoteSessionEntity?> GetAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task AddAsync(RemoteSessionEntity session, CancellationToken ct) => With(r => r.AddAsync(session, ct));
        public Task<bool> CloseAsync(Guid id, DateTimeOffset closedAtUtc, CancellationToken ct) => With(r => r.CloseAsync(id, closedAtUtc, ct));
        public Task AddForTenantAsync(RemoteSessionEntity session, CancellationToken ct) => With(r => r.AddForTenantAsync(session, ct));
        public Task<bool> CloseForTenantAsync(string tenantId, Guid id, DateTimeOffset closedAtUtc, CancellationToken ct) => With(r => r.CloseForTenantAsync(tenantId, id, closedAtUtc, ct));
        public Task<bool> UpdateRunResultAsync(string tenantId, Guid id, string status, string? prUrl, string? errorMessage, CancellationToken ct) =>
            With(r => r.UpdateRunResultAsync(tenantId, id, status, prUrl, errorMessage, ct));
        public async Task<IReadOnlyList<SessionRepoEntity>> ListReposForTenantAsync(string tenantId, Guid sessionId, CancellationToken ct) =>
            [.. (await ListAllReposForTenantAsync(tenantId, ct)).Where(r => r.SessionId == sessionId)];
        public Task AddRepoForTenantAsync(SessionRepoEntity repo, CancellationToken ct) => With(r => r.AddRepoForTenantAsync(repo, ct));
        public Task<bool> UpdateRepoRunResultAsync(string tenantId, Guid repoId, string status, string? branchName, string? prUrl, string? error, CancellationToken ct) =>
            With(r => r.UpdateRepoRunResultAsync(tenantId, repoId, status, branchName, prUrl, error, ct));
        public Task<bool> RecomputeSessionStatusForTenantAsync(string tenantId, Guid sessionId, CancellationToken ct) => With(r => r.RecomputeSessionStatusForTenantAsync(tenantId, sessionId, ct));
        public Task IncrementFixRoundsForTenantAsync(string tenantId, Guid sessionId, CancellationToken ct) => With(r => r.IncrementFixRoundsForTenantAsync(tenantId, sessionId, ct));
        public Task DecrementFixRoundsForTenantAsync(string tenantId, Guid sessionId, CancellationToken ct) => With(r => r.DecrementFixRoundsForTenantAsync(tenantId, sessionId, ct));
        public Task SetTicketFlowVersionForTenantAsync(string tenantId, Guid sessionId, int version, CancellationToken ct) => With(r => r.SetTicketFlowVersionForTenantAsync(tenantId, sessionId, version, ct));
    }
}
