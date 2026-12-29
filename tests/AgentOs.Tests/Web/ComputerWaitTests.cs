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
    private const string Colleague = "u2";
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

    // Its owner's computer is off: the task keeps its place but no slot, and what needs no computer goes on.
    [Fact]
    public void Decide_TasksWithoutTheirComputer_TakeNoSlot_AndMergesGoOn()
    {
        PlanTask Red(int n) => new(Guid.NewGuid(), n, "Done", [new PlanChange(Guid.NewGuid(), n + 20, PrChecksState.Failed, "red")], 0);
        var passed = new PlanTask(Guid.NewGuid(), 3, "Done", [new PlanChange(Guid.NewGuid(), 23, PrChecksState.Passed, null, ChangeTesting.Accepted)], 0) { HasComputer = false };
        PlanTicket ready = new(9, true, true, 1, [], false);

        var actions = AutopilotPlanner.Decide(AutopilotMode.BuildAndMerge, [ready], [Red(1) with { HasComputer = false }, Red(2) with { HasComputer = false }, passed, Red(4)]);

        actions.OfType<AutopilotAction.FixChecks>().ShouldHaveSingleItem().IssueNumber.ShouldBe(4);
        actions.OfType<AutopilotAction.Merge>().ShouldHaveSingleItem().IssueNumber.ShouldBe(3);
        actions.OfType<AutopilotAction.StartTicket>().ShouldHaveSingleItem().Number.ShouldBe(9);
        AutopilotPlanner.Decide(AutopilotMode.Build, [ready], [], canStart: false).ShouldBeEmpty();
        // The Thorough engine codes on the servers, computer or not.
        AutopilotPlanner.Decide(AutopilotMode.Build, [], [Red(1) with { HasComputer = false, CodesOnServer = true }]).ShouldHaveSingleItem();
    }

    [Fact]
    public void WaitsForComputer_CountsWorkNoSlotIsFreeFor_AndChangesWaitingForReview()
    {
        PlanTicket ready = new(1, true, true, 1, [], false);
        PlanTask Running(int n) => new(Guid.NewGuid(), n, "Running", [], 0);
        var review = new PlanTask(Guid.NewGuid(), 9, "Done", [new PlanChange(Guid.NewGuid(), 29, PrChecksState.Passed, null, Review: ChangeReview.NotReviewed)], 0) { HasComputer = false };
        bool Waits(bool canStart, IReadOnlyList<PlanTicket> tickets, params PlanTask[] tasks) =>
            AutopilotPlanner.WaitsForComputer(AutopilotMode.Build, tickets, tasks, AutopilotLimits.Default, canStart);

        Waits(false, [ready], Running(7), Running(8)).ShouldBeTrue();
        Waits(true, [ready], Running(7), Running(8)).ShouldBeFalse();   // waits for a slot, not for a computer
        Waits(true, [], review).ShouldBeTrue();
        Waits(true, [], review with { CodesOnServer = true }).ShouldBeTrue();   // its review still needs one
        Waits(false, [], Running(7)).ShouldBeFalse();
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
    private readonly HashSet<string> _online = [];
    // The Orchestrator agent: makes every move it is offered and retries every stuck task. Asked only when it decides.
    private readonly IAutopilotOrchestrator _lead = Substitute.For<IAutopilotOrchestrator>();
    private readonly List<OrchestratorBrief> _briefs = [];
    private Action? _whileDeciding;
    private string _decidedBy = AutopilotSettings.Rules;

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
            AutopilotSettings.DecidedByKey => _decidedBy,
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
        _broker.HasRunnerFor(Arg.Any<RunnerTarget>()).Returns(c => c.Arg<RunnerTarget>().TenantId == Tenant && _online.Contains(c.Arg<RunnerTarget>().MemberUserId));
        _lead.DecideAsync(Arg.Any<OrchestratorBrief>(), Arg.Any<CancellationToken>()).Returns(c =>
        {
            var brief = c.Arg<OrchestratorBrief>();
            _briefs.Add(brief);
            _whileDeciding?.Invoke();
            return new OrchestratorDecision(true, "All of it.", [.. brief.Moves.Select(m => m.Id)], [.. brief.Stuck.Select(t => new OrchestratorRetry(t.IssueNumber, "Try harder."))], [], null);
        });
        _services = new ServiceCollection().AddSingleton<ISessionRepository>(new StoredTasks(_db, tenant)).AddSingleton(boards).AddSingleton(config)
            .AddSingleton(settings).AddSingleton(tickets).AddSingleton(resolver).AddSingleton(_prs).AddSingleton(_agent).AddSingleton(_lead)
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

    private Task<IReadOnlyList<AutopilotAction>> Pass(bool connected) => Pass(connected ? [Member] : []);

    private Task<IReadOnlyList<AutopilotAction>> Pass(params string[] online)
    {
        var orchestrator = Orchestrator();
        _online.Clear();
        _online.UnionWith(online);
        return orchestrator.StepAsync(_board);
    }

    private void PullRequest(int number, PrChecksState checks)
    {
        _prs.GetStateAsync(Arg.Any<WorkspaceDescriptor>(), number, Arg.Any<CancellationToken>()).Returns(PrState.Open);
        _prs.GetChecksStateAsync(Arg.Any<WorkspaceDescriptor>(), number, Arg.Any<CancellationToken>()).Returns(checks);
        _prs.GetMergeStateAsync(Arg.Any<WorkspaceDescriptor>(), number, Arg.Any<CancellationToken>()).Returns(PrMergeState.Clean);
        _prs.GetFailedChecksAsync(Arg.Any<WorkspaceDescriptor>(), number, Arg.Any<CancellationToken>()).Returns("backend: 2 tests failed");
    }

    private void Ticket(int number, bool open = true) => _tickets.Add(new BoardTicket($"i{number}", number, $"Ticket {number}", open ? "OPEN" : "CLOSED",
        BoardTicketKind.Issue, "o", "r", $"https://github.com/o/r/issues/{number}", [StandardLabels.AiReady], null, null));

    private async Task<Guid> Task(int number, string status, string? error = null, int? pr = null, string? repoStatus = null, string member = Member, int daysAgo = 0, string brain = "Quick", int fixRounds = 0)
    {
        _ = Orchestrator();
        var task = new RemoteSessionEntity
        {
            Id = Guid.NewGuid(), TenantId = Tenant, WorkspaceId = _board.Id, MemberUserId = member, Title = $"#{number}", Status = status, IssueNumber = number,
            RepoOwner = "o", RepoName = "r", RepoDefaultBranch = "main", TicketKind = "Issue", Brain = brain, RunOnMachine = true, TicketFlowVersion = 0,
            CreatedAtUtc = DateTimeOffset.UtcNow.AddDays(-daysAgo), FixRounds = fixRounds,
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
    public async Task Pass_ARunThatFoundNoComputer_ResumesByRuleOnceItIsBack()
    {
        Ticket(125);
        await Task(125, "Failed", NoRunner);

        (await Pass(connected: false)).ShouldBeEmpty();
        _computers.IsWaiting(_board.Id).ShouldBeTrue();

        (await Pass(connected: true)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.ResumeTask>().IssueNumber.ShouldBe(125);
    }

    // The Board lets a person start the ticket again; the old attempt must not start next to it.
    [Fact]
    public async Task Pass_AnOlderAttempt_IsNotResumedNextToANewerOne()
    {
        Ticket(125);
        await Task(125, "Failed", NoRunner, daysAgo: 2);
        await Task(125, "Blocked", "needs a person");

        (await Pass(connected: true)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Pass_TheTicketIsClosedMeanwhile_TheCutShortTaskIsNotResumed()
    {
        await Pass(connected: false);   // the look at stopped tasks was just now, so only the resume rule sees the closed ticket
        Ticket(90, open: false);
        var id = await Task(90, "Failed", NoRunner);

        (await Pass(connected: true)).ShouldBeEmpty();

        (await Read(id)).Task.Status.ShouldBe("Failed");
    }

    // ── A team: each task runs on its own member's computer ──

    public static TheoryData<string> Deciders => [AutopilotSettings.Rules, "Orchestrator agent"];

    [Theory]
    [MemberData(nameof(Deciders))]
    public async Task Pass_AColleaguesTasksWithoutTheirComputer_DoNotHoldUpTheBoard(string decidedBy)
    {
        _decidedBy = decidedBy;
        Ticket(1);
        Ticket(2);
        Ticket(3);
        Ticket(4);
        await Task(1, "Failed", NoRunner, member: Colleague);   // two of them: enough to fill both slots
        await Task(4, "Failed", NoRunner, member: Colleague);
        await Task(2, "Done", pr: 22, member: Colleague);
        PullRequest(22, PrChecksState.Failed);

        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.StartTicket>().Number.ShouldBe(3);
        _computers.IsWaiting(_board.Id).ShouldBeTrue();   // the colleague's work does wait, and the Board says so

        (await Pass(Member, Colleague)).OfType<AutopilotAction.ResumeTask>().ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Pass_TheColleagueIsBack_TheAgentIsAskedAboutTheirChange()
    {
        _decidedBy = "Orchestrator agent";
        Ticket(2);
        await Task(2, "Done", pr: 22, member: Colleague);
        PullRequest(22, PrChecksState.Failed);

        (await Pass(Member)).ShouldBeEmpty();
        (await Pass(Member, Colleague)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.FixChecks>().IssueNumber.ShouldBe(2);
    }

    [Fact]
    public async Task Pass_TheAutopilotMemberIsAway_AColleaguesChangeIsStillReviewed()
    {
        Ticket(2);
        await Task(2, "Done", pr: 22, member: Colleague);
        PullRequest(22, PrChecksState.Passed);

        (await Pass(Colleague)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.RunReview>().IssueNumber.ShouldBe(2);
    }

    // The agent reads the board for a while on the computer: when that one goes meanwhile, its answer must not count as done.
    [Fact]
    public async Task Pass_TheComputerGoesWhileTheAgentDecides_TheMoveIsMadeOnceItIsBack()
    {
        _decidedBy = "Orchestrator agent";
        Ticket(3);
        _whileDeciding = _online.Clear;

        (await Pass(Member)).ShouldBeEmpty();
        (await Tasks.ListForTenantAsync(Tenant)).ShouldBeEmpty();

        _whileDeciding = null;
        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.StartTicket>().Number.ShouldBe(3);
        _briefs.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Pass_ABlockedTaskWithoutItsComputer_IsNotGivenToTheAgentToRetry()
    {
        _decidedBy = "Orchestrator agent";
        Ticket(1);
        Ticket(3);
        var id = await Task(1, "Blocked", "needs a person", member: Colleague);

        await Pass(Member);

        _briefs.ShouldHaveSingleItem().Stuck.ShouldBeEmpty();
        (await Read(id)).Task.ShouldSatisfyAllConditions(t => t.Status.ShouldBe("Blocked"), t => t.FixRounds.ShouldBe(0));
    }

    // The computer goes between the last check and the run: the round is given back, so the board looks as before — the agent
    // must be asked again all the same.
    [Fact]
    public async Task Pass_AFixThatFoundNoComputer_IsSentAgainOnceItIsBack()
    {
        _decidedBy = "Orchestrator agent";
        Ticket(2);
        var id = await Task(2, "Done", pr: 22);
        PullRequest(22, PrChecksState.Failed);
        var repo = (await Read(id)).Repo;
        _agent.RunAsync(Arg.Any<IssueWorkRequest>(), Arg.Any<CancellationToken>())
            .Returns(new IssueWorkResult(false, [new RepoWorkOutcome(repo.Id, false, "o", "r", "", "", NoRunner)], null));

        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.FixChecks>();
        for (var i = 0; i < 100 && (await Read(id)).Task is not { Status: "Done", FixRounds: 0 }; i++) { await System.Threading.Tasks.Task.Delay(50); }
        await Pass();

        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.FixChecks>().IssueNumber.ShouldBe(2);
    }

    [Theory]
    [MemberData(nameof(Deciders))]
    public async Task Pass_AColleaguesTaskOutOfFixRounds_GoesToAPerson_EvenWhileTheyAreAway(string decidedBy)
    {
        _decidedBy = decidedBy;
        Ticket(2);
        var id = await Task(2, "Done", pr: 22, member: Colleague, fixRounds: AutopilotLimits.Default.MaxFixRounds);
        PullRequest(22, PrChecksState.Failed);

        (await Pass(Member)).ShouldHaveSingleItem().ShouldBeOfType<AutopilotAction.NeedsPerson>().IssueNumber.ShouldBe(2);

        (await Read(id)).Task.Status.ShouldBe("Blocked");
        (await Pass(Member)).ShouldBeEmpty();
    }

    // The Thorough engine runs on the servers: a restart cuts it short, a missing computer doesn't.
    [Fact]
    public async Task Pass_AThoroughTaskCutShortByARestart_StartsAgain_WithoutAnyComputer()
    {
        Ticket(5);
        await Task(5, "Running", repoStatus: "Pending", brain: "Quality");

        await Pass(connected: false);
        await Pass(connected: false);

        (await Log()).ShouldContain("#5 was cut short by a restart — started it again.");
        _computers.IsWaiting(_board.Id).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BoardTicketSteps_ComputerAway_LooksAtTheAutopilotMembersComputer(bool online)
    {
        _ = Orchestrator();
        if (online) { _online.Add(Member); }
        _online.Add(Colleague);
        var steps = new BoardTicketSteps(null!, _services!.GetRequiredService<IServiceScopeFactory>(), _board, "token", null, _broker);

        steps.ComputerAway(new TicketFlow(Tenant, _board.Id, Guid.NewGuid(), 1, true)).ShouldBe(!online);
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
