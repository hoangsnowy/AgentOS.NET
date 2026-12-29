// The project orchestrator: for a board with Autopilot on, it does what a person did by hand on the lab — reads the
// board, decides (AutopilotPlanner), and acts through the same BoardTaskService the Board uses. Every decision is
// logged in plain words for the Autopilot tab. One step = one pass over a board; ProjectOrchestratorWorker runs a
// step per autopilot board every minute, and "Check now" runs one on demand. Its bounds (tasks at once, fix rounds,
// retries) are the tenant's Settings › Autopilot, read every pass. When the member's computer reports a Claude/Codex
// plan limit (IPlanLimits), a pass does nothing until the plan resets — no new work, no retries, no fix rounds — and
// then picks up the work the limit cut short.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Configuration;
using AgentOs.Domain.Workspaces;
using AgentOs.Modules.AppConfig;
using AgentOs.Modules.Integration;
using AgentOs.Modules.Pipeline.Agents;
using AgentOs.Modules.RemoteAgent;
using AgentOs.Modules.Sessions.Persistence;
using AgentOs.Modules.Sessions.Persistence.Entities;
using AgentOs.Modules.Workspaces.Persistence;
using AgentOs.Modules.Workspaces.Persistence.Entities;
using AgentOs.SharedKernel.Identity;
using AgentOs.Web.Services.BoardTasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentOs.Web.Services.Orchestration;

/// <summary>
/// Orchestrator decisions per board (newest first) for the Autopilot tab. Written through to the database
/// (workspaces.autopilot_events) so the history survives a restart; a bounded in-memory copy serves reads.
/// </summary>
public sealed class OrchestratorLog(IServiceScopeFactory scopes, ILogger<OrchestratorLog> logger)
{
    private const int Keep = 200;
    private readonly ConcurrentDictionary<(string, Guid), LinkedList<(DateTimeOffset At, string Text)>> _entries = new();
    private readonly ConcurrentDictionary<(string, Guid), bool> _loaded = new();

    public void Add(string tenantId, Guid boardId, string text)
    {
        var list = _entries.GetOrAdd((tenantId, boardId), _ => new());
        lock (list)
        {
            list.AddFirst((DateTimeOffset.UtcNow, text));
            while (list.Count > Keep) { list.RemoveLast(); }
        }
        _ = PersistAsync(tenantId, boardId, text);
    }

    /// <summary>The newest decisions; the first read for a board loads its history from the database.</summary>
    public async Task<IReadOnlyList<(DateTimeOffset At, string Text)>> RecentAsync(string tenantId, Guid boardId, int max = 50)
    {
        var key = (tenantId, boardId);
        if (_loaded.TryAdd(key, true))
        {
            try
            {
                // RLS stage 2: a caller with no tenant of its own (the worker) is bound to the board's tenant for this read.
                using var bound = AgentOs.SharedKernel.Persistence.RowLevelSecurity.TenantScopeIfUnbound(tenantId);
                using var scope = scopes.CreateScope();
                var stored = await scope.ServiceProvider.GetRequiredService<IWorkspaceRepository>()
                    .ListAutopilotEventsAsync(tenantId, boardId, Keep).ConfigureAwait(false);
                var list = _entries.GetOrAdd(key, _ => new());
                lock (list)
                {
                    var merged = Merge(stored.Select(e => (e.AtUtc, e.Text)).ToList(), list.ToList(), Keep);
                    list.Clear();
                    foreach (var e in merged) { list.AddLast(e); }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _loaded.TryRemove(key, out _);
                logger.LogWarning(ex, "Couldn't load the Autopilot history of board {Board}", boardId);
            }
        }
        if (!_entries.TryGetValue(key, out var entries)) { return []; }
        lock (entries) { return entries.Take(max).ToList(); }
    }

    /// <summary>
    /// Stored history plus what was added in memory since start, newest first. A decision added before the first read is
    /// in both — stamped separately (here, then by the database), so equal text a few seconds apart is the same line.
    /// </summary>
    internal static List<(DateTimeOffset At, string Text)> Merge(
        IReadOnlyList<(DateTimeOffset At, string Text)> stored, IReadOnlyList<(DateTimeOffset At, string Text)> memory, int keep)
    {
        var byText = stored.ToLookup(e => e.Text, e => e.At, StringComparer.Ordinal);
        var fresh = memory.Where(m => !byText[m.Text].Any(at => (at - m.At).Duration() <= SameLine));
        return [.. stored.Concat(fresh).OrderByDescending(e => e.At).Take(keep)];
    }

    private static readonly TimeSpan SameLine = TimeSpan.FromSeconds(30);

    private async Task PersistAsync(string tenantId, Guid boardId, string text)
    {
        try
        {
            // Fire-and-forget from the worker, sometimes outside the board's identity push: bind the write to the board's
            // tenant (RLS stage 2 refuses a row written with no tenant).
            using var bound = AgentOs.SharedKernel.Persistence.RowLevelSecurity.TenantScopeIfUnbound(tenantId);
            using var scope = scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IWorkspaceRepository>().AddAutopilotEventAsync(tenantId, boardId, text).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't store an Autopilot decision for board {Board}", boardId);
        }
    }
}

/// <summary>One orchestration pass over a board.</summary>
public sealed partial class ProjectOrchestrator(
    IServiceScopeFactory scopes,
    BoardTaskService tasks,
    TaskStopRegistry stops,
    IRemoteAgentBroker broker,
    OrchestratorLog log,
    ILogger<ProjectOrchestrator> logger,
    AgentOs.Web.Services.Preview.PreviewService previews,
    TicketWorkflowRunner workflows,
    RetrospectiveService retrospectives,
    IPlanLimits planLimits,
    TicketFlowService flows,
    ComputerWait computers,
    AgentOs.Web.Services.Approvals.ApprovalGateService approvals) : IDisposable
{
    /// <inheritdoc />
    public void Dispose() => _oneAtATime.Dispose();

    // Tasks seen "Running" with no live run here, by pass: one pass of grace (a run registers right after it is marked).
    private readonly ConcurrentDictionary<Guid, int> _orphanSeen = new();
    // Boards whose testing is held for a running "Try the app" preview (logged once per hold, not every pass).
    private readonly ConcurrentDictionary<Guid, bool> _heldForPreview = new();
    // Boards waiting out their member's plan limit (logged once when the wait starts, once when it ends).
    private readonly PlanLimitPause _planPause = new();
    // Runs in a row that found no computer, by task: after a few, a person is asked instead of trying on.
    private readonly ConcurrentDictionary<Guid, int> _offlineResumes = new();
    private const int MaxOfflineResumes = 3;
    // Boards whose stopped tasks were last looked at (a person may have finished them).
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _stoppedSweep = new();
    // Ticket bodies (for dependencies) change rarely; read each at most every 10 minutes.
    private readonly ConcurrentDictionary<(Guid, int), (DateTimeOffset At, IReadOnlyList<int> Deps)> _deps = new();
    // Dependencies that aren't on the board (a pull request, an issue outside the project): asked at their source.
    private readonly OffBoardDependencies _offBoard = new(TimeProvider.System);
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    // Tasks held at the plan gate (asked, not approved) per board, this pass: no automatic retry may start them.
    private readonly ConcurrentDictionary<Guid, IReadOnlySet<Guid>> _planHeld = new();

    public static AutopilotMode ParseMode(string? value) =>
        Enum.TryParse<AutopilotMode>(value, ignoreCase: true, out var mode) ? mode : AutopilotMode.Off;

    /// <summary>Run one pass over <paramref name="board"/>; returns the decisions taken (also logged).</summary>
    public async Task<IReadOnlyList<AutopilotAction>> StepAsync(WorkspaceEntity board, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(board);
        var mode = ParseMode(board.Autopilot);
        if (mode == AutopilotMode.Off) { return []; }
        await _oneAtATime.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var member = board.AutopilotUserId ?? board.CreatedByUserId ?? string.Empty;
            // The member's AI plan hit its limit: nothing starts, nothing is retried, until it resets.
            if (WaitsForPlan(board, member))
            {
                _lastPicture.TryRemove(board.Id, out _);
                return [];
            }
            using var identity = AmbientIdentity.Push(board.TenantId, member);
            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var tenant = board.TenantId;
            var pat = await sp.GetRequiredService<IAppConfigStore>().GetForTenantAsync(tenant, board.CredentialRef, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(pat))
            {
                log.Add(tenant, board.Id, "Paused: GitHub access has expired — reconnect the project.");
                computers.Hide(board.Id);
                return [];
            }
            var sessionsRepo = sp.GetRequiredService<ISessionRepository>();
            var prs = sp.GetRequiredService<IPrCreationService>();
            var limits = await AutopilotSettings.ReadLimitsAsync(sp.GetRequiredService<ISettings>(), tenant, ct).ConfigureAwait(false);
            var boardDesc = new BoardDescriptor(board.Id, tenant, board.Kind, board.ProjectOwner, board.ProjectScope,
                board.ProjectNumber, board.ProjectNodeId, pat, board.Project);
            var tickets = (await sp.GetRequiredService<IBoardTicketService>().ListTicketsAsync(boardDesc, ct).ConfigureAwait(false)).Items
                .Where(IsWorkable)
                .ToList();
            var sessions = (await sessionsRepo.ListForTenantAsync(tenant, ct).ConfigureAwait(false)).Where(s => s.WorkspaceId == board.Id).ToList();
            var repos = (await sessionsRepo.ListAllReposForTenantAsync(tenant, ct).ConfigureAwait(false)).ToLookup(r => r.SessionId);
            // Every agent of a ticket works on its member's computer: without one, that work waits and the rest goes on.
            bool Connected(string user) => broker.HasRunnerFor(new RunnerTarget(tenant, user));
            var forced = await sp.GetRequiredService<ISettings>().GetStringAsync(AppConfigKeys.LlmForceProvider, tenant, null, ct).ConfigureAwait(false);
            bool OnServer(RemoteSessionEntity s) => AgentOs.Modules.Pipeline.Sessions.EngineSelection.IsQuality(s.Brain) && !string.Equals(forced?.Trim(), "RemoteAgent", StringComparison.OrdinalIgnoreCase);
            bool CanCode(RemoteSessionEntity s) => OnServer(s) || Connected(s.MemberUserId);
            if (await RecoverOrphansAsync(board, sessions, repos, sessionsRepo, CanCode, ct).ConfigureAwait(false))
            {
                sessions = (await sessionsRepo.ListForTenantAsync(tenant, ct).ConfigureAwait(false)).Where(s => s.WorkspaceId == board.Id).ToList();
                repos = (await sessionsRepo.ListAllReposForTenantAsync(tenant, ct).ConfigureAwait(false)).ToLookup(r => r.SessionId);
            }
            await CloseSupersededAsync(board, pat, sessions, repos, sp, ct).ConfigureAwait(false);
            // A person merged a stopped task's change, or closed its ticket: the task is over (not stuck).
            if (await SettleStoppedAsync(board, pat, tickets, sessions, repos, sp, ct).ConfigureAwait(false))
            {
                sessions = (await sessionsRepo.ListForTenantAsync(tenant, ct).ConfigureAwait(false)).Where(s => s.WorkspaceId == board.Id).ToList();
                repos = (await sessionsRepo.ListAllReposForTenantAsync(tenant, ct).ConfigureAwait(false)).ToLookup(r => r.SessionId);
            }
            // A maintainer answered a blocked task on its ticket: it runs again (and is no longer stuck for this pass).
            if (await ResumeAnsweredAsync(board, mode, pat, tickets, sessions, repos, limits, CanCode, sp, ct).ConfigureAwait(false))
            {
                sessions = (await sessionsRepo.ListForTenantAsync(tenant, ct).ConfigureAwait(false)).Where(s => s.WorkspaceId == board.Id).ToList();
                repos = (await sessionsRepo.ListAllReposForTenantAsync(tenant, ct).ConfigureAwait(false)).ToLookup(r => r.SessionId);
            }

            // Proposed changes: merged ones are recorded; open ones get their check state. Every task carries its
            // persisted fix rounds — the one counter the caps read, whichever engine sent the change back — and its
            // ticket flow (the version it started with, for its ticket's labels), so the rules skip what the flow skips.
            var labels = TicketLabels(tickets);
            var taskFlows = new Dictionary<int, EffectiveTicketFlow>();
            var planTasks = new List<PlanTask>();
            // Approval policy (E1.5) of this project: the gates each task waits at — read only here; asking is a move.
            var policy = await approvals.PolicyAsync(board, ct).ConfigureAwait(false);
            var planHeld = new HashSet<Guid>();
            if (policy.Requires(AgentOs.Domain.Governance.ApprovalGate.Plan))
            {
                foreach (var s in sessions.Where(s => s.Status is not ("Closed" or "Merged")))
                {
                    var plan = await approvals.CheckAsync(board, policy, s.Id, AgentOs.Domain.Governance.ApprovalGate.Plan, s.FixRounds, ct).ConfigureAwait(false);
                    // Only a task Autopilot held for its plan has a request; a person's own draft is theirs to run.
                    if (plan.Request is null) { continue; }
                    if (!plan.MayProceed) { planHeld.Add(s.Id); }
                    if (s.Status == "Draft") { planTasks.Add(new PlanTask(s.Id, s.IssueNumber ?? 0, "Draft", [], s.FixRounds) { PlanApproval = plan }); }
                }
            }
            _planHeld[board.Id] = planHeld;
            // Work that was cut short goes on only while it is still wanted: its ticket is open here, and no newer task took it over.
            var openTickets = tickets.Where(t => !IsClosed(t)).Select(t => (t.RepoOwner, t.RepoName, t.Number)).ToHashSet();
            var resumable = sessions.Where(s => s.Status is "Failed" && !workflows.IsRunning(tenant, s.Id)
                && openTickets.Contains((s.RepoOwner, s.RepoName, s.IssueNumber)) && !ClosedPullRequests.IsSuperseded(s, sessions)).ToList();
            // (Its own member's plan: the board's Autopilot member's was looked at before this pass.)
            foreach (var s in resumable.Where(s => CutShortByPlanLimit(s, repos) && planLimits.Current(tenant, s.MemberUserId) is null))
            {
                planTasks.Add(new PlanTask(s.Id, s.IssueNumber ?? 0, "Failed", [], s.FixRounds) { CutShortByPlanLimit = true });
            }
            foreach (var s in resumable.Where(s => ResumesWhenConnected(s, repos)))
            {
                planTasks.Add(new PlanTask(s.Id, s.IssueNumber ?? 0, "Failed", [], s.FixRounds) { CutShortByOfflineComputer = true });
            }
            foreach (var s in sessions.Where(s => s.Status is "Done" or "Merged" or "Closed")) { _offlineResumes.TryRemove(s.Id, out _); }
            foreach (var s in sessions.Where(s => s.Status is "Running" or "Done"))
            {
                // Its MAF workflow drives it, or an agent works on it while it reads "Done" (the Designer checks its screens): a running
                // slot, and no step-by-step moves on it.
                if (workflows.IsRunning(tenant, s.Id) || (s.Status == "Done" && stops.IsRunning(tenant, s.Id)))
                {
                    planTasks.Add(new PlanTask(s.Id, s.IssueNumber ?? 0, "Running", [], s.FixRounds));
                    continue;
                }
                var open = new List<PlanChange>();
                foreach (var r in repos[s.Id].Where(r => r.Status is "Done" or "Reviewing" or "Reviewed" or "ChangesRequested" or "Testing" or "Accepted" or "Rejected"
                    && PrNumber(r.PrUrl) is not null))
                {
                    var desc = BoardTaskService.RepoDescriptor(board, tenant, r.Owner, r.Repo, r.DefaultBranch, pat);
                    var number = PrNumber(r.PrUrl)!.Value;
                    var state = s.Status == "Done" ? await prs.GetStateAsync(desc, number, ct).ConfigureAwait(false) : PrState.Unknown;
                    if (state == PrState.Closed)
                    {
                        log.Add(tenant, board.Id, await ClosedPullRequests.SettleAsync(sessionsRepo, s, r, number, sessions, ct).ConfigureAwait(false));
                        continue;
                    }
                    if (state == PrState.Merged)
                    {
                        await sessionsRepo.UpdateRepoRunResultAsync(tenant, r.Id, "Merged", r.BranchName, r.PrUrl, null, ct).ConfigureAwait(false);
                        await sessionsRepo.RecomputeSessionStatusForTenantAsync(tenant, s.Id, ct).ConfigureAwait(false);
                        // Merged by a person: the tracker ticket follows (GitHub closes its issue from "Closes #N").
                        await TicketWrites.MoveAsync(sp, board, desc, s.IssueNumber, TicketMilestone.Merged, ct).ConfigureAwait(false);
                        continue;
                    }
                    var checks = s.Status == "Done" ? await prs.GetChecksStateAsync(desc, number, ct).ConfigureAwait(false) : PrChecksState.Pending;
                    var report = checks == PrChecksState.Failed ? await prs.GetFailedChecksAsync(desc, number, ct).ConfigureAwait(false) : null;
                    var testing = r.Status switch
                    {
                        "Testing" => ChangeTesting.Testing,
                        "Accepted" => ChangeTesting.Accepted,
                        "Rejected" => ChangeTesting.Rejected,
                        _ => ChangeTesting.Untested,
                    };
                    // A change waits for review only while it is fresh ("Done"); once tested it was reviewed (or predates review).
                    var review = r.Status switch
                    {
                        "Done" => ChangeReview.NotReviewed,
                        "Reviewing" => ChangeReview.Reviewing,
                        "ChangesRequested" => ChangeReview.ChangesRequested,
                        _ => ChangeReview.Approved,
                    };
                    var merge = s.Status == "Done" ? await prs.GetMergeStateAsync(desc, number, ct).ConfigureAwait(false) : PrMergeState.Unknown;
                    var findings = testing == ChangeTesting.Rejected || review == ChangeReview.ChangesRequested ? r.Error : null;
                    open.Add(new PlanChange(r.Id, number, checks, report, testing, findings, merge, r.DefaultBranch, review));
                }
                var flow = await TaskFlowAsync(board, s.TicketFlowVersion, taskFlows, ct).ConfigureAwait(false);
                var plan = flow.Definition.Resolve(LabelsOf(s, labels));
                // The Design gate reads the review of the task's CURRENT change (its fix round): a fix round starts afresh.
                AgentOs.Domain.Sessions.DesignReview? design = null;
                if (plan.Runs(TicketStepKind.Design) && sp.GetService<AgentOs.Domain.Sessions.IDesignReviewStore>() is { } reviews)
                {
                    design = await reviews.GetAsync(tenant, s.Id, s.FixRounds, ct).ConfigureAwait(false);
                    // A check a restart cut short reads "Checking" with nothing running: it waits for the Designer again.
                    if (design is { Status: AgentOs.Domain.Sessions.DesignReviewStatus.Checking, OwnerDecided: false } && !stops.IsRunning(tenant, s.Id))
                    {
                        design = await reviews.SaveVerdictAsync(tenant, s.Id, design.Run, new AgentOs.Domain.Sessions.DesignVerdictUpdate(AgentOs.Domain.Sessions.DesignReviewStatus.Pending), ct)
                            .ConfigureAwait(false) ?? design;
                    }
                }
                planTasks.Add(new PlanTask(s.Id, s.IssueNumber ?? 0, s.Status, open, s.FixRounds)
                {
                    DiffApproval = s.Status == "Done"
                        ? await approvals.CheckAsync(board, policy, s.Id, AgentOs.Domain.Governance.ApprovalGate.Diff, s.FixRounds, ct).ConfigureAwait(false)
                        : AgentOs.Domain.Governance.ApprovalCheck.Proceed,
                    MergeApproval = s.Status == "Done"
                        ? await approvals.CheckAsync(board, policy, s.Id, AgentOs.Domain.Governance.ApprovalGate.Merge, s.FixRounds, ct).ConfigureAwait(false)
                        : AgentOs.Domain.Governance.ApprovalCheck.Proceed,
                    Flow = plan,
                    Design = design?.Gate ?? AgentOs.Domain.Sessions.DesignGateState.NotChecked,
                    DesignFindings = design?.Gate == AgentOs.Domain.Sessions.DesignGateState.ChangesRequested ? design.ChangeRequest() : null,
                    DesignRetryable = design?.CanRetryAutomatically == true,
                });
            }

            // Whose computer each task's agents work on, and whether it is there now.
            var taskOf = sessions.ToDictionary(s => s.Id);
            planTasks = planTasks.ConvertAll(t => t with { HasComputer = Connected(taskOf[t.SessionId].MemberUserId), CodesOnServer = OnServer(taskOf[t.SessionId]) });

            // Tickets: a ticket with any task that isn't closed is the person's or already handled — never doubled.
            var liveIssues = sessions.Where(s => s.Status != "Closed").Select(s => (s.IssueNumber, s.RepoOwner, s.RepoName)).ToHashSet();
            var resolver = sp.GetRequiredService<ISourceProviderResolver>();
            resolver.TryResolve(board.Kind, out var provider);
            var planTickets = new List<PlanTicket>();
            var onBoard = tickets.Select(t => t.Number!.Value).ToHashSet();
            foreach (var t in tickets)
            {
                var live = liveIssues.Contains((t.Number, t.RepoOwner, t.RepoName));
                var deps = NeedsDependencies(t, live) ? await DependenciesAsync(provider, board, tenant, pat, t, onBoard, ct).ConfigureAwait(false) : [];
                planTickets.Add(PlanTicketOf(t, live, deps));
            }

            var canTest = true;
            var canStart = Connected(member);
            // Someone is trying the app on a computer: its ports are taken, and a test run would start a second copy of
            // the same app on them (and, unless the app keeps its data per checkout, on the same data). Testing waits;
            // coding and merging go on — unless the project is listed under Settings › Autopilot › Test while trying.
            if (previews.IsActiveOnBoard(tenant, board.Id)
                && AutopilotSettings.HoldsTestingWhileTrying(
                    await sp.GetRequiredService<ISettings>().GetStringAsync(AutopilotSettings.TestWhileTryingKey, tenant, null, ct).ConfigureAwait(false),
                    board.Name, board.Id))
            {
                canTest = false;
                if (_heldForPreview.TryAdd(board.Id, true)) { log.Add(tenant, board.Id, "Testing waits while the app is being tried — it resumes when the preview stops."); }
            }
            else
            {
                _heldForPreview.TryRemove(board.Id, out _);
            }
            var (actions, settles) = await DecideAsync(board, mode, member, pat, tickets, planTickets, planTasks, sessions, repos, canTest, canStart, CanCode, limits, sp, ct).ConfigureAwait(false);
            // Deciding may itself have hit the limit (the Orchestrator agent answers on the member's computer).
            if (WaitsForPlan(board, member)) { return []; }
            // Deciding takes a while (the agent reads the board), and a computer can go meanwhile: what lost its own is left out.
            var planned = planTasks.ToDictionary(t => t.SessionId);
            bool StillThere(AutopilotAction a) => !AutopilotPlanner.TakesSlot(a) || (AutopilotPlanner.SessionOf(a) is { } id
                ? AutopilotPlanner.HasWhatItNeeds(a, planned[id] with { HasComputer = Connected(taskOf[id].MemberUserId) }) : Connected(member));
            actions = actions.Where(StillThere).ToList();
            var waits = AutopilotPlanner.WaitsForComputer(mode, planTickets, planTasks, limits, canStart);
            if (computers.Observe(board.Id, waits, Connected(member)) is { } line) { log.Add(tenant, board.Id, line); }
            foreach (var action in actions)
            {
                await ExecuteAsync(action, board, member, pat, tickets, sp, ct).ConfigureAwait(false);
            }
            if (settles && _lastPicture.TryGetValue(board.Id, out var picture)) { _lastPicture[board.Id] = picture with { Settled = true }; }
            return actions;
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or Octokit.ApiException or InvalidOperationException or TimeoutException)
        {
            logger.LogWarning(ex, "Autopilot pass failed for board {Board}", board.Id);
            log.Add(board.TenantId, board.Id, $"Couldn't read the project this time ({ex.Message}); will try again.");
            computers.Hide(board.Id);
            return [];
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    private async Task ExecuteAsync(AutopilotAction action, WorkspaceEntity board, string member, string pat,
        IReadOnlyList<BoardTicket> tickets, IServiceProvider sp, CancellationToken ct)
    {
        var tenant = board.TenantId;
        switch (action)
        {
            case AutopilotAction.StartTicket start:
            {
                var ticket = tickets.First(t => t.Number == start.Number);
                var curated = (await sp.GetRequiredService<IWorkspaceRepository>().ListReposForTenantAsync(tenant, board.Id, ct).ConfigureAwait(false))
                    .FirstOrDefault(r => r.Owner == ticket.RepoOwner && r.Repo == ticket.RepoName);
                // Gone since the pass decided: a later pass starts it once a computer is there.
                if (!broker.HasRunnerFor(new RunnerTarget(tenant, member))) { break; }
                var session = await tasks.CreateAsync(tenant, member, board.Id, ticket.Number, $"#{ticket.Number} {ticket.Title}", ticket.ItemNodeId,
                    ticket.Kind.ToString(), [new BoardTaskService.TaskRepo(ticket.RepoOwner!, ticket.RepoName!, curated?.DefaultBranch ?? "main", curated?.Id)],
                    runOnMachine: true, ticketType: ticket.Labels.FirstOrDefault(l => l.StartsWith("type:", StringComparison.OrdinalIgnoreCase)), ct: ct).ConfigureAwait(false);
                // The ticket runs the board's ticket flow as it is now — snapshotted on the task, so a later change of the
                // flow never changes a ticket under way (MAF workflow or, after a restart, the step-by-step passes).
                var flow = await flows.ResolveAsync(tenant, board.Id, ct).ConfigureAwait(false);
                LogRefused(board, flow);
                await sp.GetRequiredService<ISessionRepository>().SetTicketFlowVersionForTenantAsync(tenant, session.Id, flow.Version, ct).ConfigureAwait(false);
                var plan = flow.Definition.Resolve(ticket.Labels);
                var flowNote = flow.Version == 0 && plan.Skipped.Count == 0 ? "" : $" · ticket flow v{flow.Version}: {plan.Summary}";
                // Approval policy (E1.5): the task is created, but the Coding agent starts only once an approver approved the
                // plan on Board › Tasks (a later pass starts it then).
                var policy = await approvals.PolicyAsync(board, ct).ConfigureAwait(false);
                if (policy.Requires(AgentOs.Domain.Governance.ApprovalGate.Plan))
                {
                    await approvals.RequestAsync(board, session, AgentOs.Domain.Governance.ApprovalGate.Plan, ticket.HtmlUrl, ct: ct).ConfigureAwait(false);
                    log.Add(tenant, board.Id, $"#{start.Number} is ready to start — it waits for an approver to approve the plan (Board › Tasks){flowNote}.");
                    break;
                }
                // A MAF workflow runs the ticket's whole agent flow (TicketWorkflow); step by step, the passes drive it.
                var engine = await sp.GetRequiredService<AgentOs.Domain.Configuration.ISettings>()
                    .GetAsync(AgentOs.Modules.Pipeline.Agents.AutopilotSettings.TicketEngineKey, tenant, ct).ConfigureAwait(false);
                if (AgentOs.Modules.Pipeline.Agents.AutopilotSettings.UsesMafWorkflow(engine.Value)
                    && workflows.Start(board, pat, session.Id, start.Number, ParseMode(board.Autopilot) == AutopilotMode.BuildAndMerge, plan, flow.Version))
                {
                    log.Add(tenant, board.Id, start.Why + " (on your computer) — a MAF workflow runs it" + flowNote + ".");
                    break;
                }
                var started = await tasks.StartAsync(tenant, session.Id, ct: ct).ConfigureAwait(false);
                log.Add(tenant, board.Id, started == TaskStart.Started
                    ? start.Why + " (on your computer)" + flowNote
                    : $"Couldn't start #{start.Number}: {started}.");
                break;
            }
            case AutopilotAction.ResumeTask resume:
            {
                // A plain restart: no change request, so no fix round is counted.
                if (resume.AfterOfflineComputer) { _offlineResumes.AddOrUpdate(resume.SessionId, 1, (_, n) => n + 1); }
                var resumed = await tasks.StartAsync(tenant, resume.SessionId, ct: ct).ConfigureAwait(false);
                log.Add(tenant, board.Id, resumed == TaskStart.Started ? resume.Why : $"Couldn't pick #{resume.IssueNumber} up again: {resumed}.");
                break;
            }
            case AutopilotAction.FixChecks fix:
                // The round is counted (persisted) by the restart itself: BoardTaskService increments FixRounds.
                var restarted = await tasks.StartAsync(tenant, fix.SessionId,
                    "The pull request's automated checks failed. Fix the cause (not the test, unless the test itself is wrong) so they pass:\n\n" + fix.Report,
                    ct: ct).ConfigureAwait(false);
                log.Add(tenant, board.Id, restarted == TaskStart.Started ? fix.Why : $"Couldn't send #{fix.IssueNumber} back: {restarted}.");
                break;
            case AutopilotAction.UpdateBranch update:
            {
                var sessions = sp.GetRequiredService<ISessionRepository>();
                var repo = (await sessions.ListReposForTenantAsync(tenant, update.SessionId, ct).ConfigureAwait(false)).First(r => r.Id == update.RepoId);
                var error = await sp.GetRequiredService<IPrCreationService>().UpdateBranchAsync(
                    BoardTaskService.RepoDescriptor(board, tenant, repo.Owner, repo.Repo, repo.DefaultBranch, pat), update.PrNumber, ct).ConfigureAwait(false);
                log.Add(tenant, board.Id, error is null ? update.Why : $"Couldn't update #{update.IssueNumber}'s branch: {error}");
                break;
            }
            case AutopilotAction.RunReview review:
            {
                var reviewed = await tasks.ReviewAsync(tenant, review.SessionId, ct: ct).ConfigureAwait(false);
                log.Add(tenant, board.Id, reviewed == TaskStart.Started ? review.Why : $"Couldn't review #{review.IssueNumber}: {reviewed}.");
                break;
            }
            case AutopilotAction.RunTests test:
            {
                // A ticket whose flow runs the Design gate gets its screenshots taken by this test run (the planner read the
                // task's flow already — nothing is looked up again here).
                var tested = await tasks.TestAsync(tenant, test.SessionId, captureDesign: test.CaptureDesign, ct: ct).ConfigureAwait(false);
                log.Add(tenant, board.Id, tested == TaskStart.Started ? test.Why : $"Couldn't test #{test.IssueNumber}: {tested}.");
                break;
            }
            case AutopilotAction.RunDesign check:
            {
                var checking = await tasks.DesignAsync(tenant, check.SessionId, automaticRetry: check.Retry, ct: ct).ConfigureAwait(false);
                log.Add(tenant, board.Id, checking == TaskStart.Started ? check.Why : $"Couldn't check #{check.IssueNumber}'s design: {checking}.");
                break;
            }
            case AutopilotAction.Merge merge:
            {
                var sessions = sp.GetRequiredService<ISessionRepository>();
                var repo = (await sessions.ListReposForTenantAsync(tenant, merge.SessionId, ct).ConfigureAwait(false)).First(r => r.Id == merge.RepoId);
                var desc = BoardTaskService.RepoDescriptor(board, tenant, repo.Owner, repo.Repo, repo.DefaultBranch, pat);
                var error = await sp.GetRequiredService<IPrCreationService>().MergeAsync(desc, merge.PrNumber, ct).ConfigureAwait(false);
                if (error is null)
                {
                    await sessions.UpdateRepoRunResultAsync(tenant, repo.Id, "Merged", repo.BranchName, repo.PrUrl, null, ct).ConfigureAwait(false);
                    await sessions.RecomputeSessionStatusForTenantAsync(tenant, merge.SessionId, ct).ConfigureAwait(false);
                    log.Add(tenant, board.Id, merge.Why);
                    if (await TicketWrites.MoveAsync(sp, board, desc, merge.IssueNumber, TicketMilestone.Merged, ct).ConfigureAwait(false)
                        && TicketWrites.Tracker(board) is { } tracker)
                    {
                        log.Add(tenant, board.Id, $"{tracker.TicketKey(merge.IssueNumber)} moved to {tracker.DoneState}.");
                    }
                    // Self-improvement: what this ticket taught becomes the project's practices.
                    retrospectives.AfterMerge(tenant, member, board.Id, $"{repo.Owner}/{repo.Repo}", $"#{merge.IssueNumber}");
                }
                else
                {
                    log.Add(tenant, board.Id, $"Couldn't merge #{merge.IssueNumber} (PR #{merge.PrNumber}): {error}");
                }
                break;
            }
            case AutopilotAction.RequestApproval request:
            {
                var sessions = sp.GetRequiredService<ISessionRepository>();
                var session = (await sessions.ListForTenantAsync(tenant, ct).ConfigureAwait(false)).FirstOrDefault(s => s.Id == request.SessionId);
                if (session is null) { break; }
                // What the approver reads: the pull request (the task's first one; every one is listed on the task).
                var link = (await sessions.ListReposForTenantAsync(tenant, request.SessionId, ct).ConfigureAwait(false))
                    .Select(r => r.PrUrl).FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));
                await approvals.RequestAsync(board, session, request.Gate, link, ct: ct).ConfigureAwait(false);
                log.Add(tenant, board.Id, request.Why);
                break;
            }
            case AutopilotAction.NeedsPerson ask:
                await StopForAPersonAsync(ask, board, pat, sp, ct).ConfigureAwait(false);
                break;
        }
    }

    // The task goes to a person: its changes stop with the reason, or with the question the Orchestrator agent asks.
    private async Task StopForAPersonAsync(AutopilotAction.NeedsPerson ask, WorkspaceEntity board, string pat, IServiceProvider sp, CancellationToken ct)
    {
        var tenant = board.TenantId;
        var sessions = sp.GetRequiredService<ISessionRepository>();
        // Deciding takes a while: somebody may have sent it back or closed it meanwhile, and then nothing waits.
        if ((await sessions.ListForTenantAsync(tenant, ct).ConfigureAwait(false)).FirstOrDefault(s => s.Id == ask.SessionId)
            is not { Status: not ("Running" or "Closed" or "Merged") } task) { return; }
        var stopped = (await sessions.ListReposForTenantAsync(tenant, task.Id, ct).ConfigureAwait(false)).Where(r => StopsWith(ask, task.Status, r.Status)).ToList();
        foreach (var r in stopped)
        {
            // A question keeps what was found: the next coding run needs both.
            var reason = ask.Question is { } q ? new OpenQuestion(q, null, string.IsNullOrWhiteSpace(r.Error) ? ask.Reason : r.Error).Text : ask.Reason;
            await sessions.UpdateRepoRunResultAsync(tenant, r.Id, "Blocked", r.BranchName, r.PrUrl, reason, ct).ConfigureAwait(false);
        }
        if (stopped.Count > 0) { await sessions.RecomputeSessionStatusForTenantAsync(tenant, task.Id, ct).ConfigureAwait(false); }
        log.Add(tenant, board.Id, ask.Why);
        if (ask.Question is null || await CommentOnTicketAsync(board, pat, task, QuestionComment(ask.Question), sp, ct).ConfigureAwait(false)) { return; }
        // Not on the ticket: a task that waits shows it on the Board; about another one the agent may ask again.
        _asked.TryRemove(task.Id, out _);
        log.Add(tenant, board.Id, $"Couldn't put the question on ticket #{ask.IssueNumber}" + (stopped.Count > 0 ? " — it is on Board › Tasks." : "."));
    }

    // A question also takes the place of the reason a task is blocked with already. A task that couldn't finish stays as it is.
    private static bool StopsWith(AutopilotAction.NeedsPerson ask, string task, string change)
    {
        if (ask.Question is not null) { return task != "Failed" && (change == "Blocked" || HoldsAProposedChange(change)); }
        return HoldsAProposedChange(change) || (ask.BlockAll && change is not ("Merged" or "Closed" or "Blocked"));
    }

    // A repo whose proposed change is waiting on Autopilot — opened, reviewed or tested (the statuses a session counts as
    // "Done", minus Merged). NeedsPerson blocks exactly these: it used to block only "Done", so a change the Reviewer had
    // asked to fix ("ChangesRequested") stayed Done, never reached the Orchestrator agent's stuck list, and the same
    // "Stopped fixing … It needs you." line was logged on every pass.
    internal static bool HoldsAProposedChange(string? status) =>
        status is "Done" or "Accepted" or "Rejected" or "Reviewed" or "ChangesRequested";

    // A task still "Running" whose run is not alive in this process lost it — the host restarted mid-way (a lab update,
    // a deploy). It would otherwise read "Working…" forever. A test that was cut short goes back to untested (it runs
    // again); coding that was cut short is restarted from scratch (Try again). Returns whether anything changed.
    private async Task<bool> RecoverOrphansAsync(WorkspaceEntity board, IReadOnlyList<RemoteSessionEntity> sessions,
        ILookup<Guid, SessionRepoEntity> repos, ISessionRepository sessionsRepo, Func<RemoteSessionEntity, bool> canCode, CancellationToken ct)
    {
        var tenant = board.TenantId;
        var changed = false;
        foreach (var s in sessions.Where(s => s.Status == "Running"))
        {
            if (stops.IsRunning(tenant, s.Id) || workflows.IsRunning(tenant, s.Id)) { _orphanSeen.TryRemove(s.Id, out _); continue; }
            if (_orphanSeen.AddOrUpdate(s.Id, 1, (_, n) => n + 1) < 2) { continue; }
            _orphanSeen.TryRemove(s.Id, out _);
            var children = repos[s.Id].ToList();
            var wasCoding = children.Any(r => r.Status is "Pending" or "Running");
            foreach (var r in children.Where(r => r.Status is "Testing" or "Reviewing"))
            {
                await sessionsRepo.UpdateRepoRunResultAsync(tenant, r.Id, "Done", r.BranchName, r.PrUrl, null, ct).ConfigureAwait(false);
            }
            // Nowhere to run it now: marked as such — the Board says so, and it resumes when the computer is back.
            var away = wasCoding && !canCode(s);
            foreach (var r in children.Where(r => away && r.Status is "Pending" or "Running"))
            {
                // One that ran with a person's answer waits with it again.
                var answered = OpenQuestion.In(r.Error) is not null;
                await sessionsRepo.UpdateRepoRunResultAsync(tenant, r.Id, answered ? "Blocked" : "Failed", r.BranchName, r.PrUrl, answered ? r.Error : ComputerWait.CutShort, ct).ConfigureAwait(false);
            }
            await sessionsRepo.RecomputeSessionStatusForTenantAsync(tenant, s.Id, ct).ConfigureAwait(false);
            if (away)
            {
                log.Add(tenant, board.Id, $"#{s.IssueNumber} was cut short by a restart — it starts again when its computer is connected.");
            }
            else if (wasCoding)
            {
                // (With the answer it was started with, when it waited for one.)
                var restarted = await tasks.StartAsync(tenant, s.Id, changeRequest: OpenQuestion.Of(children)?.Answer, ct: ct).ConfigureAwait(false);
                log.Add(tenant, board.Id, restarted == TaskStart.Started
                    ? $"#{s.IssueNumber} was cut short by a restart — started it again."
                    : $"#{s.IssueNumber} was cut short by a restart and couldn't restart: {restarted}.");
            }
            else
            {
                log.Add(tenant, board.Id, $"#{s.IssueNumber}'s review or test was cut short by a restart — it will run again.");
            }
            changed = true;
        }
        return changed;
    }

    // True while the board's member waits out a plan limit (and logs the start and the end of the wait once each).
    private bool WaitsForPlan(WorkspaceEntity board, string member)
    {
        var (paused, line) = _planPause.Observe(board.Id, planLimits.Current(board.TenantId, member));
        if (line is not null) { log.Add(board.TenantId, board.Id, line); }
        return paused;
    }

    // A failed task whose run the member's plan limit cut short (its error is the CLI's limit notice) — nothing failed.
    internal static bool CutShortByPlanLimit(RemoteSessionEntity session, ILookup<Guid, SessionRepoEntity> repos) =>
        PlanLimitDetector.IsPlanLimit(session.Error) || repos[session.Id].Any(r => r.Status == "Failed" && PlanLimitDetector.IsPlanLimit(r.Error));

    // A failed task whose run found no computer to run on — nothing failed either. A connection that keeps breaking is a
    // person's to look at: after a few runs in a row it stays Failed, with that reason, like any other failure.
    private bool ResumesWhenConnected(RemoteSessionEntity session, ILookup<Guid, SessionRepoEntity> repos) =>
        !CutShortByPlanLimit(session, repos) && CutShortByOfflineComputer(session, repos)
        && _offlineResumes.GetValueOrDefault(session.Id) < MaxOfflineResumes;

    internal static bool CutShortByOfflineComputer(RemoteSessionEntity session, ILookup<Guid, SessionRepoEntity> repos) =>
        TaskFailure.IsOfflineComputer(session.Error) || repos[session.Id].Any(r => r.Status == "Failed" && TaskFailure.IsOfflineComputer(r.Error));

    private static bool IsClosed(BoardTicket t) => string.Equals(t.State, "CLOSED", StringComparison.OrdinalIgnoreCase);

    // Stopped tasks a person finished (merged the change, or closed the ticket); true when any was settled. One pull request
    // read per stopped task, so every few minutes is enough.
    private async Task<bool> SettleStoppedAsync(WorkspaceEntity board, string pat, IReadOnlyList<BoardTicket> tickets,
        IReadOnlyList<RemoteSessionEntity> sessions, ILookup<Guid, SessionRepoEntity> repos, IServiceProvider sp, CancellationToken ct)
    {
        if (_stoppedSweep.TryGetValue(board.Id, out var last) && DateTimeOffset.UtcNow - last < TimeSpan.FromMinutes(5)) { return false; }
        _stoppedSweep[board.Id] = DateTimeOffset.UtcNow;
        var tenant = board.TenantId;
        var closed = tickets.Where(IsClosed).Select(t => (t.RepoOwner, t.RepoName, t.Number)).ToHashSet();
        var settled = false;
        foreach (var s in sessions.Where(s => s.Status is "Blocked" or "Failed" && s.IssueNumber.HasValue
            && !stops.IsRunning(tenant, s.Id) && !workflows.IsRunning(tenant, s.Id)))
        {
            WorkspaceDescriptor Describe(SessionRepoEntity r) => BoardTaskService.RepoDescriptor(board, tenant, r.Owner, r.Repo, r.DefaultBranch, pat);
            var ofTask = repos[s.Id].ToList();
            var outcome = await StoppedTasks.SettleAsync(sp.GetRequiredService<IPrCreationService>(), sp.GetRequiredService<ISessionRepository>(), s, ofTask,
                closed.Contains((s.RepoOwner, s.RepoName, s.IssueNumber)), Describe, ct).ConfigureAwait(false);
            if (outcome is null) { continue; }
            // Merged by a person: the tracker ticket follows (GitHub closes its issue from "Closes #N") — unless a newer task
            // still works on it.
            if (outcome.Merged && !ClosedPullRequests.IsSuperseded(s, sessions)) { await TicketWrites.MoveAsync(sp, board, Describe(ofTask[0]), s.IssueNumber, TicketMilestone.Merged, ct).ConfigureAwait(false); }
            log.Add(tenant, board.Id, outcome.Line);
            settled = true;
        }
        return settled;
    }

    // What the ticket still waits for: the numbers its description names, without the ones done off the board.
    private async Task<IReadOnlyList<int>> DependenciesAsync(ISourceProvider? provider, WorkspaceEntity board, string tenant, string pat, BoardTicket t,
        IReadOnlySet<int> onBoard, CancellationToken ct)
    {
        var named = await NamedDependenciesAsync(provider, board, tenant, pat, t, ct).ConfigureAwait(false);
        if (provider is null || named.Count == 0) { return named; }
        var repo = BoardTaskService.RepoDescriptor(board, tenant, t.RepoOwner!, t.RepoName!, "main", pat);
        return await _offBoard.WaitsForAsync(board.Id, $"{t.RepoOwner}/{t.RepoName}", named, onBoard,
            (number, token) => provider.IsTicketDoneAsync(repo, number, token), ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<int>> NamedDependenciesAsync(ISourceProvider? provider, WorkspaceEntity board, string tenant, string pat, BoardTicket t, CancellationToken ct)
    {
        if (t.Number is not { } number) { return []; }
        var key = (board.Id, number);
        if (_deps.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(10)) { return cached.Deps; }
        if (provider is null) { return []; }
        string? body;
        try
        {
            body = await provider.ReadTicketBodyAsync(BoardTaskService.RepoDescriptor(board, tenant, t.RepoOwner!, t.RepoName!, "main", pat), number, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or Octokit.ApiException or InvalidOperationException or TaskCanceledException)
        {
            return cached.Deps ?? [];
        }
        var deps = TicketDependencies.Parse(body);
        _deps[key] = (DateTimeOffset.UtcNow, deps);
        return deps;
    }

    /// <summary>A ticket Autopilot can work on: a real ticket (not a draft) with a number and a repository for its code —
    /// a tracker ticket (Jira / Azure DevOps) gets its repository from the board (TrackerRepoMap).</summary>
    internal static bool IsWorkable(BoardTicket t) =>
        t.Kind != BoardTicketKind.DraftIssue && t.Number is not null && t.RepoOwner is not null && t.RepoName is not null;

    // Only an open, approved ticket without a task has its dependencies read (one ticket read each, cached).
    internal static bool NeedsDependencies(BoardTicket t, bool live) =>
        !live && !string.Equals(t.State, "CLOSED", StringComparison.OrdinalIgnoreCase) && t.Labels.Contains(StandardLabels.AiReady);

    /// <summary>The planner's view of a ticket: open, approved (<c>ai:ready</c>), its priority label, what it waits for.</summary>
    internal static PlanTicket PlanTicketOf(BoardTicket t, bool live, IReadOnlyList<int> deps)
    {
        ArgumentNullException.ThrowIfNull(t);
        var open = !string.Equals(t.State, "CLOSED", StringComparison.OrdinalIgnoreCase);
        var ai = t.Labels.Contains(StandardLabels.AiReady);
        var priority = t.Labels.Contains("p0") ? 0 : t.Labels.Contains("p1") ? 1 : 2;
        return new PlanTicket(t.Number!.Value, open, ai, priority, open && ai && !live ? deps : [], live);
    }

    // Each ticket's labels by (repo, number) — what a task's ticket flow is resolved for.
    internal static Dictionary<(string Owner, string Repo, int Number), IReadOnlyList<string>> TicketLabels(IReadOnlyList<BoardTicket> tickets)
    {
        var map = new Dictionary<(string, string, int), IReadOnlyList<string>>();
        foreach (var t in tickets.Where(t => t.Number.HasValue && t.RepoOwner is not null && t.RepoName is not null))
        {
            map.TryAdd((t.RepoOwner!, t.RepoName!, t.Number.GetValueOrDefault()), t.Labels);
        }
        return map;
    }

    // A task's ticket labels now; without its ticket on the board, the type label it was created with.
    internal static IReadOnlyList<string> LabelsOf(RemoteSessionEntity task, IReadOnlyDictionary<(string Owner, string Repo, int Number), IReadOnlyList<string>> labels) =>
        task is { IssueNumber: { } n, RepoOwner: { } o, RepoName: { } r } && labels.TryGetValue((o, r, n), out var l) ? l
        : task.TicketType is { Length: > 0 } type ? [type] : [];

    // The flow a task runs (the version it started with), once per version per pass.
    private async Task<EffectiveTicketFlow> TaskFlowAsync(WorkspaceEntity board, int? snapshot, Dictionary<int, EffectiveTicketFlow> memo, CancellationToken ct)
    {
        var key = snapshot ?? -1;
        if (memo.TryGetValue(key, out var known)) { return known; }
        var flow = await flows.ForTaskAsync(board.TenantId, board.Id, snapshot, ct).ConfigureAwait(false);
        LogRefused(board, flow);
        memo[key] = flow;
        return flow;
    }

    private readonly ConcurrentDictionary<(Guid Board, string Why), bool> _refusedLogged = new();

    // A stored flow that breaks a safety rule runs as the built-in one: said once per board in the Autopilot log.
    private void LogRefused(WorkspaceEntity board, EffectiveTicketFlow flow)
    {
        if (flow.Refused is { } why && _refusedLogged.TryAdd((board.Id, why), true)) { log.Add(board.TenantId, board.Id, why); }
    }

    private static int? PrNumber(string? url)
    {
        if (string.IsNullOrEmpty(url)) { return null; }
        var i = url.LastIndexOf("/pull/", StringComparison.Ordinal);
        return i >= 0 && int.TryParse(url.AsSpan(i + "/pull/".Length).TrimEnd('/'), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;
    }
}

/// <summary>Runs a pass over every autopilot board each minute. A board's failure never stops the others.</summary>
public sealed class ProjectOrchestratorWorker(IServiceScopeFactory scopes, ProjectOrchestrator orchestrator, ILogger<ProjectOrchestratorWorker> logger) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await TickAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>One pass over every board. Whatever goes wrong — a time-out reads as a cancellation too — ends that board's pass only.</summary>
    internal async Task TickAsync(CancellationToken stoppingToken)
    {
        IReadOnlyList<WorkspaceEntity> boards;
        try
        {
            using var scope = scopes.CreateScope();
            boards = await scope.ServiceProvider.GetRequiredService<IWorkspaceRepository>().ListAutopilotAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Autopilot couldn't list its boards; retrying next tick.");
            return;
        }
        foreach (var board in boards)
        {
            try
            {
                await orchestrator.StepAsync(board, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Autopilot pass failed for board {Board}; the other boards go on.", board.Id);
            }
        }
    }
}
