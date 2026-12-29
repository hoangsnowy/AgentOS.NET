// Whole Autopilot passes over a board with the real orchestrator, task service and task store. Only the source control, the
// computer, the Coding agent and the Orchestrator agent's answers are fakes.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Configuration;
using AgentOs.Domain.Governance;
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

public abstract class AutopilotPassTestBase : IAsyncDisposable
{
    protected const string Tenant = "t1";
    protected const string Member = "u1";

    private readonly DbContextOptions<SessionsDbContext> _db = new DbContextOptionsBuilder<SessionsDbContext>().UseInMemoryDatabase($"computer-{Guid.NewGuid()}").Options;
    protected IPrCreationService Prs { get; } = Substitute.For<IPrCreationService>();
    protected IRemoteAgentBroker Broker { get; } = Substitute.For<IRemoteAgentBroker>();
    protected IIssueWorkAgent Agent { get; } = Substitute.For<IIssueWorkAgent>();
    private readonly List<BoardTicket> _tickets = [];
    private readonly List<string> _log = [];
    protected ComputerWait Computers { get; } = new();
    protected WorkspaceEntity Board { get; } = new()
    {
        Id = Guid.NewGuid(), TenantId = Tenant, Name = "Shop", Kind = SourceProviderKind.GitHub, CredentialRef = "c", Autopilot = "Build", AutopilotUserId = Member,
    };
    protected ServiceProvider? Services { get; private set; }
    private ProjectOrchestrator? _orchestrator;
    protected HashSet<string> Online { get; } = [];
    // The Orchestrator agent: makes every move it is offered and retries every stuck task. Asked only when it decides.
    private readonly IAutopilotOrchestrator _lead = Substitute.For<IAutopilotOrchestrator>();
    protected List<OrchestratorBrief> Briefs { get; } = [];
    protected Action? WhileDeciding { get; set; }
    protected string DecidedBy { get; set; } = AutopilotSettings.Rules;
    // What it answers instead, when a test scripts it.
    protected Func<OrchestratorBrief, OrchestratorDecision>? Decide { get; set; }
    // The ticket's comments: what AgentOS.NET posts ends up here, under the owner's account, and with whole seconds of the ticket's
    // own clock, as on GitHub.
    protected ImmutableList<TicketDiscussionComment> Comments { get; set; } = [];
    protected TimeSpan TicketClock { get; set; }
    // The runs that are under way in this server.
    protected TaskStopRegistry Stops { get; } = new();
    public static TheoryData<string> Deciders => [AutopilotSettings.Rules, "Orchestrator agent"];
    protected Dictionary<string, string> Settings { get; } = [];
    protected IApprovalStore Approvals { get; } = Substitute.For<IApprovalStore>();
    protected string? CommentsNote { get; set; }
    protected IWorkspaceRepository Boards { get; } = Substitute.For<IWorkspaceRepository>();
    protected IBoardTicketService Tickets { get; } = Substitute.For<IBoardTicketService>();
    // The Board's own hand on a task (Board › Tasks), over the same store.
    protected BoardTaskService OnTheBoard()
    {
        _ = Orchestrator();
        return new BoardTaskService(Services!.GetRequiredService<IServiceScopeFactory>(), Substitute.For<ISessionRunFeed>(), new TaskStopRegistry(), Options.Create(new PipelineOptions()));
    }
    protected IPlanLimits Limits { get; } = Substitute.For<IPlanLimits>();   // no plan limit: Current answers null

    public async ValueTask DisposeAsync()
    {
        _orchestrator?.Dispose();
        if (Services is not null) { await Services.DisposeAsync(); }
    }

    protected ISessionRepository Tasks => Services!.GetRequiredService<ISessionRepository>();

    protected ProjectOrchestrator Orchestrator()
    {
        if (_orchestrator is not null) { return _orchestrator; }
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(Tenant);
        Boards.GetForTenantAsync(Tenant, Board.Id, Arg.Any<CancellationToken>()).Returns(Board);
        Boards.ListReposForTenantAsync(Tenant, Board.Id, Arg.Any<CancellationToken>()).Returns([]);
        Boards.When(b => b.AddAutopilotEventAsync(Tenant, Board.Id, Arg.Any<string>(), Arg.Any<CancellationToken>())).Do(c => { lock (_log) { _log.Add(c.ArgAt<string>(2)); } });
        var config = Substitute.For<IAppConfigStore>();
        config.GetForTenantAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("token");
        var settings = Substitute.For<ISettings>();
        settings.GetAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(c => new SettingValue(c.ArgAt<string>(0) switch
        {
            AutopilotSettings.DecidedByKey => DecidedBy,
            AutopilotSettings.TicketEngineKey => AutopilotSettings.StepByStep,
            var key => Settings.GetValueOrDefault(key),
        }, SettingSource.Default));
        Tickets.ListTicketsAsync(Arg.Any<BoardDescriptor>(), Arg.Any<CancellationToken>()).Returns(_ => new BoardTickets([.. _tickets]));
        var provider = Substitute.For<ISourceProvider>();
        provider.ReadTicketAsync(Arg.Any<WorkspaceDescriptor>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ => new TicketContent("Do it.", [.. Comments]) { CommentsNote = CommentsNote });
        Prs.CommentAsync(Arg.Any<WorkspaceDescriptor>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(c => { Comment(c.ArgAt<string>(2)); return true; });
        var resolver = Substitute.For<ISourceProviderResolver>();
        resolver.TryResolve(SourceProviderKind.GitHub, out Arg.Any<ISourceProvider?>()).Returns(c => { c[1] = provider; return true; });
        // A started run stays under way: these tests look at what a pass decides, not at the run.
        Agent.RunAsync(Arg.Any<IssueWorkRequest>(), Arg.Any<CancellationToken>()).Returns(new TaskCompletionSource<IssueWorkResult>().Task);
        Broker.HasRunnerFor(Arg.Any<RunnerTarget>()).Returns(c => c.Arg<RunnerTarget>().TenantId == Tenant && Online.Contains(c.Arg<RunnerTarget>().MemberUserId));
        _lead.DecideAsync(Arg.Any<OrchestratorBrief>(), Arg.Any<CancellationToken>()).Returns(c =>
        {
            var brief = c.Arg<OrchestratorBrief>();
            Briefs.Add(brief);
            WhileDeciding?.Invoke();
            return Decide?.Invoke(brief) ?? new OrchestratorDecision(true, "All of it.", [.. brief.Moves.Select(m => m.Id)], [.. brief.Stuck.Select(t => new OrchestratorRetry(t.IssueNumber, "Try harder."))], [], null);
        });
        Services = new ServiceCollection().AddSingleton<ISessionRepository>(new StoredTasks(_db, tenant)).AddSingleton(Boards).AddSingleton(config)
            .AddSingleton(settings).AddSingleton(Tickets).AddSingleton(resolver).AddSingleton(Prs).AddSingleton(Agent).AddSingleton(_lead)
            .AddSingleton(Approvals).AddSingleton(Substitute.For<ITicketFlowStore>()).AddSingleton<IMemoryStore>(new NullMemoryStore()).BuildServiceProvider();
        var scopes = Services.GetRequiredService<IServiceScopeFactory>();
        var tasks = new BoardTaskService(scopes, Substitute.For<ISessionRunFeed>(), Stops, Options.Create(new PipelineOptions()));
        var log = new OrchestratorLog(scopes, NullLogger<OrchestratorLog>.Instance);
        var retrospectives = new RetrospectiveService(scopes, tasks, log, NullLogger<RetrospectiveService>.Instance);
        _orchestrator = new ProjectOrchestrator(scopes, tasks, Stops, Broker, log, NullLogger<ProjectOrchestrator>.Instance,
            new PreviewService(Substitute.For<IRunnerPreviewBroker>(), scopes),
            new TicketWorkflowRunner(scopes, tasks, log, NullLogger<TicketWorkflowRunner>.Instance, retrospectives, Limits, Broker),
            retrospectives, Limits, new TicketFlowService(scopes, NullLogger<TicketFlowService>.Instance), Computers,
            new ApprovalGateService(scopes, TimeProvider.System, NullLogger<ApprovalGateService>.Instance));
        return _orchestrator;
    }

    protected Task<IReadOnlyList<AutopilotAction>> Pass(bool connected) => Pass(connected ? [Member] : []);

    protected Task<IReadOnlyList<AutopilotAction>> Pass(params string[] online)
    {
        var orchestrator = Orchestrator();
        Online.Clear();
        Online.UnionWith(online);
        return orchestrator.StepAsync(Board);
    }

    protected void PullRequest(int number, PrChecksState checks)
    {
        Prs.GetStateAsync(Arg.Any<WorkspaceDescriptor>(), number, Arg.Any<CancellationToken>()).Returns(PrState.Open);
        Prs.GetChecksStateAsync(Arg.Any<WorkspaceDescriptor>(), number, Arg.Any<CancellationToken>()).Returns(checks);
        Prs.GetMergeStateAsync(Arg.Any<WorkspaceDescriptor>(), number, Arg.Any<CancellationToken>()).Returns(PrMergeState.Clean);
        Prs.GetFailedChecksAsync(Arg.Any<WorkspaceDescriptor>(), number, Arg.Any<CancellationToken>()).Returns("backend: 2 tests failed");
    }

    // (An immutable list: a run in the background reads the ticket while a pass writes on it.)
    protected void Comment(string body, string author = "owner", string association = "OWNER", TimeSpan later = default)
    {
        var comment = new TicketDiscussionComment(author, association, DateTimeOffset.FromUnixTimeSeconds((DateTimeOffset.UtcNow + TicketClock + later).ToUnixTimeSeconds()), body);
        lock (_log) { Comments = Comments.Add(comment); }
    }

    // The run finds no computer: nothing happened, and the change goes back to where it stood.
    protected static IssueWorkResult NeverRan(Guid repo) =>
        new(false, [new RepoWorkOutcome(repo, false, "o", "r", "", "", "LLM call failed: No remote dev runner connected for you.")], null);

    protected static async Task Eventually(Func<Task<bool>> happened)
    {
        for (var i = 0; i < 100 && !await happened(); i++) { await System.Threading.Tasks.Task.Delay(50); }
        (await happened()).ShouldBeTrue();
    }

    protected void Ticket(int number, bool open = true) => _tickets.Add(new BoardTicket($"i{number}", number, $"Ticket {number}", open ? "OPEN" : "CLOSED",
        BoardTicketKind.Issue, "o", "r", $"https://github.com/o/r/issues/{number}", [StandardLabels.AiReady], null, null));

    protected async Task<Guid> Task(int number, string status, string? error = null, int? pr = null, string? repoStatus = null, string member = Member, int daysAgo = 0, string brain = "Quick", int fixRounds = 0)
    {
        _ = Orchestrator();
        var task = new RemoteSessionEntity
        {
            Id = Guid.NewGuid(), TenantId = Tenant, WorkspaceId = Board.Id, MemberUserId = member, Title = $"#{number}", Status = status, IssueNumber = number,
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

    protected async Task<(RemoteSessionEntity Task, SessionRepoEntity Repo)> Read(Guid id) =>
        ((await Tasks.ListForTenantAsync(Tenant)).Single(s => s.Id == id), (await Tasks.ListReposForTenantAsync(Tenant, id)).Single());

    protected async Task<List<string>> Log()
    {
        _ = Orchestrator();
        await System.Threading.Tasks.Task.Yield();
        lock (_log) { return [.. _log]; }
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
        public Task MarkTicketAnswerForTenantAsync(string tenantId, Guid sessionId, DateTimeOffset answeredAt, CancellationToken ct) => With(r => r.MarkTicketAnswerForTenantAsync(tenantId, sessionId, answeredAt, ct));
        public Task IncrementFixRoundsForTenantAsync(string tenantId, Guid sessionId, CancellationToken ct) => With(r => r.IncrementFixRoundsForTenantAsync(tenantId, sessionId, ct));
        public Task DecrementFixRoundsForTenantAsync(string tenantId, Guid sessionId, CancellationToken ct) => With(r => r.DecrementFixRoundsForTenantAsync(tenantId, sessionId, ct));
        public Task SetTicketFlowVersionForTenantAsync(string tenantId, Guid sessionId, int version, CancellationToken ct) => With(r => r.SetTicketFlowVersionForTenantAsync(tenantId, sessionId, version, ct));
    }
}
