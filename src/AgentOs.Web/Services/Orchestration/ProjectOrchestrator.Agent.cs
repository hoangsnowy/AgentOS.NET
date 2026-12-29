// Autopilot's decision step. By default the Orchestrator agent decides (Settings › Autopilot › Decided by): it gets the
// board's whole state and every legal move the rules allow — uncapped — picks the moves and their order, retries stuck
// tasks with guidance and asks a person precise questions — also about a task that isn't stuck yet, when no agent can fix
// what was found. The task then waits (Blocked, with the question) until a maintainer answers on the ticket, and the
// answer comes back to the agent. The rules stay the guardrail: only legal moves can be
// picked, AutopilotPlanner.WithinCaps applies the slot caps to its picks, and retries are bounded per task (Settings ›
// Autopilot: fix rounds + Orchestrator retries, against the task's persisted fix rounds). The agent is asked only when the
// board changed and there is something to choose; when it can't answer (no computer, timeout), that pass follows the rules.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Configuration;
using AgentOs.Domain.Sessions;
using AgentOs.Domain.Workspaces;
using AgentOs.Modules.Pipeline.Agents;
using AgentOs.Modules.Sessions.Persistence.Entities;
using AgentOs.Modules.Workspaces.Persistence.Entities;
using AgentOs.Web.Services.BoardTasks;
using Microsoft.Extensions.DependencyInjection;

namespace AgentOs.Web.Services.Orchestration;

public sealed partial class ProjectOrchestrator
{
    /// <summary>The retries the agent may still spend on a task: its persisted fix rounds (every change sent back to the
    /// Coding agent, by anyone) count against the rules' rounds plus the agent's own (Settings › Autopilot) — so a
    /// restart grants nothing new.</summary>
    internal static int RetriesLeft(int fixRounds, AutopilotLimits limits) =>
        Math.Clamp(limits.MaxFixRounds + limits.MaxAgentRetries - fixRounds, 0, limits.MaxAgentRetries);

    // What the agent last decided on, by board.
    private readonly ConcurrentDictionary<Guid, Picture> _lastPicture = new();
    private const int MaxSamePicture = 3;
    private readonly ConcurrentDictionary<Guid, string> _asked = new();
    private readonly ConcurrentDictionary<Guid, bool> _agentDown = new();

    /// <summary>The board as the Orchestrator agent decided on it. When its answer started nothing the picture is settled: the same one
    /// gets the same answer, so it isn't asked again. When it did start something, the same picture only comes back because that never
    /// took place, and the agent chooses again — a few times in a row at most.</summary>
    /// <param name="Computers">Whose computers were there: one that comes and goes takes its runs with it, and that isn't "nothing came of it".</param>
    private sealed record Picture(string Signature, bool Settled, int Times, string Computers);

    /// <summary>What a pass does next. <paramref name="Settles"/>: the agent decided, and nothing it chose starts a run.</summary>
    private sealed record Decided(IReadOnlyList<AutopilotAction> Actions, bool Settles = false);

    private async Task<Decided> DecideAsync(WorkspaceEntity board, AutopilotMode mode, string member, string pat,
        IReadOnlyList<BoardTicket> tickets, IReadOnlyList<PlanTicket> planTickets, IReadOnlyList<PlanTask> planTasks,
        IReadOnlyList<RemoteSessionEntity> sessions, ILookup<Guid, SessionRepoEntity> repos, bool canTest, bool canStart,
        Func<RemoteSessionEntity, bool> canCode, AutopilotLimits limits, IServiceProvider sp, CancellationToken ct)
    {
        var tenant = board.TenantId;
        var decidedBy = await sp.GetRequiredService<ISettings>().GetAsync(AutopilotSettings.DecidedByKey, tenant, ct).ConfigureAwait(false);
        // The agent answers on the board member's computer: without it, the rules decide.
        if (!AutopilotSettings.AgentDecides(decidedBy.Value) || !canTest || !canStart)
        {
            // What a missing computer cut short left the board as it was: the agent chooses again once it is back.
            if (!canStart) { _lastPicture.TryRemove(board.Id, out _); }
            return new(AutopilotPlanner.Decide(mode, planTickets, planTasks, canTest, limits, canStart));
        }

        var candidates = AutopilotPlanner.Decide(mode, planTickets, planTasks, canTest, limits.Uncapped, canStart);
        var running = planTasks.Count(t => t.Status == "Running");
        var testing = planTasks.Count(t => t.OpenChanges.Any(c => c.Testing == ChangeTesting.Testing));
        // Work a plan limit cut short is picked up by rule, first — it isn't a decision, and must not wait on one. So are the
        // approval policy's moves (E1.5): asking an approver, starting a task whose plan was approved, and stopping one that was
        // rejected or that nobody can approve. And a task that is out of fix rounds while its computer is away: the agent can't
        // retry it, so it goes to a person now.
        var away = sessions.Where(s => !canCode(s)).Select(s => s.Id).ToHashSet();
        var computers = string.Join('|', sessions.Where(s => s.Status is not ("Closed" or "Merged") && canCode(s)).Select(s => s.MemberUserId).Distinct().Order(StringComparer.Ordinal));
        if (_lastPicture.TryGetValue(board.Id, out var picture) && picture.Computers != computers) { _lastPicture.TryRemove(board.Id, out _); }
        var resumes = candidates.Where(a => a is AutopilotAction.ResumeTask or AutopilotAction.RequestApproval or AutopilotAction.NeedsPerson { FromApproval: true }
            || (a is AutopilotAction.NeedsPerson n && away.Contains(n.SessionId))).ToList();
        // A task an approval gate stopped (rejected, nobody can approve) or holds at its plan is never retried around it.
        var held = _planHeld.GetValueOrDefault(board.Id) ?? new HashSet<Guid>();
        var gated = candidates.OfType<AutopilotAction.NeedsPerson>().Where(n => n.FromApproval).Select(n => n.SessionId).Concat(held).ToHashSet();
        var acknowledged = new HashSet<Guid>();
        var stuck = (await WithAnswersAsync(StuckTasks(tickets, planTickets, sessions.Where(canCode).ToList(), repos, candidates, limits), acknowledged, board, pat, sessions, repos, sp, ct).ConfigureAwait(false))
            .Where(s => !gated.Contains(s.SessionId)).ToList();
        var moves = candidates.Where(a => a is not AutopilotAction.NeedsPerson and not AutopilotAction.ResumeTask and not AutopilotAction.RequestApproval)
            .Select((a, i) => (Id: "M" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), Action: a)).ToList();
        var epics = await EpicsAsync(board, tenant, pat, tickets, sp, ct).ConfigureAwait(false);
        var freeSlots = Math.Max(0, limits.MaxParallel - running - resumes.Count(AutopilotPlanner.TakesSlot));
        if (stuck.Count == 0 && epics.Count == 0 && !moves.Exists(m => HasAChoice(m.Action, freeSlots)))
        {
            // What was settled had its effect (a branch brought up to date, its checks running): when the same picture comes back, it
            // is a new one. One that isn't settled keeps its count.
            if (_lastPicture.TryGetValue(board.Id, out var before) && before.Settled) { _lastPicture.TryRemove(board.Id, out _); }
            return new(AutopilotPlanner.WithinCaps(resumes, running, testing, limits));
        }
        // What the maintainers wrote about the tasks with findings: the findings alone don't say what was settled since.
        var words = new Dictionary<Guid, MaintainerWords>();
        foreach (var about in moves.Select(m => m.Action).OfType<AutopilotAction.FixChecks>().Select(f => f.SessionId))
        {
            var ticket = await ReadTicketAsync(board, pat, sessions.First(s => s.Id == about), sp, ct).ConfigureAwait(false);
            if (WordsOn(ticket, repos[about]) is { } written) { words[about] = written; }
        }
        MaintainerWords? WordsFor(AutopilotAction a) => a is AutopilotAction.FixChecks f ? words.GetValueOrDefault(f.SessionId) : null;
        // Ask only when something changed: the same picture gets the same answer (and costs the member's quota).
        var signature = Signature(moves.Select(m => m.Action.Why + WordsFor(m.Action)?.Digest), stuck.Select(s => $"{s.IssueNumber}:{s.Situation}:{s.RetriesLeft}:{s.PersonAnswer}:{s.Maintainers?.Digest}")
            .Concat(epics.Select(e => $"epic {e.IssueNumber}"))
            .Concat(tickets.Where(t => string.Equals(t.State, "CLOSED", StringComparison.OrdinalIgnoreCase)).Select(t => $"closed {t.Number}")), freeSlots);
        var seen = 0;
        if (_lastPicture.TryGetValue(board.Id, out var last) && last.Signature == signature)
        {
            seen = last.Times;
            if (!last.Settled && seen >= MaxSamePicture)
            {
                log.Add(tenant, board.Id, $"The same next step was started {MaxSamePicture} times and nothing came of it — Autopilot waits until something changes on the board.");
                last = last with { Settled = true };
                _lastPicture[board.Id] = last;
            }
            if (last.Settled) { return new(AutopilotPlanner.WithinCaps(resumes, running, testing, limits)); }
        }

        var recent = (await log.RecentAsync(tenant, board.Id, 12).ConfigureAwait(false)).Select(e => e.Text).ToList();
        var brief = new OrchestratorBrief(board.Id, tenant, member, board.Name, mode.ToString(),
            Snapshot(tickets, planTickets, planTasks, sessions),
            moves.Select(m => new OrchestratorMove(m.Id, KindOf(m.Action), IssueOf(m.Action), m.Action.Why) { Maintainers = WordsFor(m.Action) }).ToList(),
            stuck, freeSlots, recent) { Epics = epics };
        // Metrics first: the decision's LLM call is an agent run in Insights like every other agent's.
        OrchestratorDecision decision;
        var decidedAt = DateTimeOffset.UtcNow;
        using (var calls = AgentOs.Domain.Llm.LlmCallScope.Begin())
        {
            decision = await sp.GetRequiredService<IAutopilotOrchestrator>().DecideAsync(brief, ct).ConfigureAwait(false);
            await tasks.SaveAgentRunAsync(tenant, member, "Orchestrator", $"Orchestrator · {board.Name}", decidedAt, calls.Calls).ConfigureAwait(false);
        }
        if (!decision.Ran)
        {
            // The member's plan hit its limit while the agent decided: the pass waits (StepAsync logs it), no fallback.
            if (planLimits.Current(tenant, member) is not null) { return new([]); }
            if (_agentDown.TryAdd(board.Id, true))
            {
                log.Add(tenant, board.Id, $"The Orchestrator agent couldn't decide ({decision.Error}) — following the rules until it can.");
            }
            return new(AutopilotPlanner.Decide(mode, planTickets, planTasks, canTest, limits, canStart));
        }
        _agentDown.TryRemove(board.Id, out _);
        // Open until the pass has carried the answer out (StepAsync settles it): one that breaks off is decided again, but not for ever.
        _lastPicture[board.Id] = new Picture(signature, Settled: false, seen + 1, computers);
        if (!string.IsNullOrWhiteSpace(decision.Reasoning)) { log.Add(tenant, board.Id, "Orchestrator: " + decision.Reasoning); }

        var byId = moves.ToDictionary(m => m.Id, m => m.Action, StringComparer.Ordinal);
        var picked = AutopilotPlanner.WithinCaps(resumes.Concat(decision.MoveIds.Select(id => byId[id])), running, testing, limits).ToList();
        var starts = picked.Count(AutopilotPlanner.TakesSlot);
        running += starts;
        var settled = starts == 0;

        // Stuck tasks: retried with the agent's guidance (bounded), asked about, or — when it did neither — marked for a
        // person the way the rules would.
        var retried = new HashSet<int>();
        foreach (var retry in decision.Retries)
        {
            if (running >= limits.MaxParallel) { break; }
            var task = stuck.First(s => s.IssueNumber == retry.IssueNumber);
            // Its computer went away while the agent decided: nothing starts, the person's answer stays unread, and it is asked again.
            if (!canCode(sessions.First(s => s.Id == task.SessionId)))
            {
                settled = false;
                continue;
            }
            // A guided retry is a change request: it counts as one more (persisted) fix round of the task.
            var request = task.PersonAnswer is { } said ? $"{retry.Guidance}\n\nThe maintainer's answer, in their own words: {said}" : retry.Guidance;
            var started = await tasks.StartAsync(tenant, task.SessionId, changeRequest: request, ct: ct).ConfigureAwait(false);
            if (started != TaskStart.Started) { continue; }
            settled = false;
            retried.Add(task.IssueNumber);
            running++;
            log.Add(tenant, board.Id, $"Orchestrator started #{task.IssueNumber} again with guidance: {Short(retry.Guidance)}");
            // The reply is used up: a signed acknowledgement after it, so a failed attempt leads to a new question.
            if (task.PersonAnswer is not null && !acknowledged.Contains(task.SessionId))
            {
                await CommentOnTicketAsync(board, pat, sessions.First(s => s.Id == task.SessionId),
                    PersonAnswers.Acknowledgement("trying again with your answer."), sp, ct).ConfigureAwait(false);
            }
        }
        // A person said a ticket is done or no longer wanted: close it (with their reason) and the task with it.
        foreach (var close in decision.Closes)
        {
            // An epic whose scope is delivered: closed with the agent's summary — no person needed (reopen to undo).
            if (stuck.All(s => s.IssueNumber != close.IssueNumber))
            {
                var epic = tickets.FirstOrDefault(t => t.Number == close.IssueNumber);
                if (epic is { RepoOwner: { } eo, RepoName: { } en } && await TicketWrites.CloseAsync(sp, board,
                        BoardTaskService.RepoDescriptor(board, tenant, eo, en, "main", pat), close.IssueNumber,
                        ClosedByAgent(close.Reason), ct).ConfigureAwait(false))
                {
                    retried.Add(close.IssueNumber);
                    log.Add(tenant, board.Id, $"Closed epic #{close.IssueNumber}: {close.Reason}");
                }
                continue;
            }
            var task = stuck.First(s => s.IssueNumber == close.IssueNumber);
            var session = sessions.First(s => s.Id == task.SessionId);
            // Thank the person only when they answered; a ticket the agent closes on its own (an epic with a stuck task,
            // its scope delivered) says so, like an epic without one.
            var closing = task.PersonAnswer is null
                ? ClosedByAgent(close.Reason)
                : PersonAnswers.Acknowledgement($"closing #{close.IssueNumber}: {close.Reason}");
            if (!await CloseTicketAsync(board, pat, session, closing, sp, ct).ConfigureAwait(false))
            {
                continue;
            }
            await sp.GetRequiredService<AgentOs.Modules.Sessions.Persistence.ISessionRepository>()
                .UpdateRunResultAsync(tenant, session.Id, "Closed", session.PrUrl, null, ct).ConfigureAwait(false);
            retried.Add(close.IssueNumber);
            log.Add(tenant, board.Id, task.PersonAnswer is null
                ? $"Closed #{close.IssueNumber}: {close.Reason}"
                : $"Closed #{close.IssueNumber} after your answer: {close.Reason}");
        }
        foreach (var question in decision.Questions)
        {
            var fix = moves.Where(m => !decision.MoveIds.Contains(m.Id)).Select(m => m.Action).OfType<AutopilotAction.FixChecks>()
                .FirstOrDefault(f => f.IssueNumber == question.IssueNumber);
            var task = stuck.Find(s => s.IssueNumber == question.IssueNumber);
            if ((fix?.SessionId ?? task?.SessionId) is not { } about) { continue; }
            // A task held at an approval isn't the agent's to go on with, so an answer would lead nowhere.
            if (gated.Contains(about))
            {
                log.Add(tenant, board.Id, $"#{question.IssueNumber} waits for an approver first, so this isn't asked on its ticket: {question.Question}");
                continue;
            }
            var session = sessions.First(s => s.Id == about);
            // A maintainer wrote while the agent was deciding: it decides again with that, instead of asking what may be settled.
            var known = fix is null ? task!.Maintainers : words.GetValueOrDefault(about);
            if (WordsOn(await ReadTicketAsync(board, pat, session, sp, ct).ConfigureAwait(false), repos[about]) is { } now && now != known)
            {
                settled = false;
                continue;
            }
            // The task waits with the question from here on (StopForAPersonAsync). One that couldn't finish has no change to hold:
            // only this process knows that it was asked about.
            if (session.Status == "Failed")
            {
                if (_asked.TryGetValue(about, out var asked) && asked == question.Question) { continue; }
                _asked[about] = question.Question;
            }
            picked.Add(new AutopilotAction.NeedsPerson(about, question.IssueNumber, fix?.Report ?? task!.Situation,
                $"Asked you about #{question.IssueNumber}: {question.Question}") { Question = question.Question });
        }
        var handled = retried.Concat(decision.Questions.Select(q => q.IssueNumber)).ToHashSet();
        picked.AddRange(candidates.OfType<AutopilotAction.NeedsPerson>().Where(n => !handled.Contains(n.IssueNumber) && !resumes.Contains(n)));
        return new(picked, settled);
    }

    /// <summary>The comment on a ticket the Orchestrator agent closes on its own (nobody was asked): its reason, and how to undo it.</summary>
    internal static string ClosedByAgent(string reason) =>
        $"Closing — {reason}\n\n<sub>Closed by the AgentOS.NET Orchestrator agent: everything this ticket covers is delivered. Reopen it if anything is missing.</sub>\n";

    private readonly ConcurrentDictionary<(Guid Board, int Issue), (DateTimeOffset At, string Body, string Decisions)> _epicBodies = new();

    // Open umbrella tickets (labelled for a person) with their text and the maintainer decisions in their comments — read
    // at most every 10 minutes each, body and comments in one call.
    private async Task<List<OrchestratorEpic>> EpicsAsync(WorkspaceEntity board, string tenant, string pat, IReadOnlyList<BoardTicket> tickets,
        IServiceProvider sp, CancellationToken ct)
    {
        var epics = new List<OrchestratorEpic>();
        var resolver = sp.GetRequiredService<ISourceProviderResolver>();
        if (!resolver.TryResolve(board.Kind, out var provider) || provider is null) { return epics; }
        foreach (var t in tickets.Where(t => t.Number.HasValue && t.RepoOwner is not null && t.RepoName is not null
                     && !string.Equals(t.State, "CLOSED", StringComparison.OrdinalIgnoreCase) && t.Labels.Contains(StandardLabels.NeedsHuman)))
        {
            var number = t.Number.GetValueOrDefault();
            if (!_epicBodies.TryGetValue((board.Id, number), out var cached) || DateTimeOffset.UtcNow - cached.At > TimeSpan.FromMinutes(10))
            {
                TicketContent ticket;
                try
                {
                    var max = sp.GetService<AgentOs.Domain.Configuration.ISettings>() is { } settings
                        ? await AutopilotSettings.ReadTicketDiscussionCommentsAsync(settings, tenant, ct).ConfigureAwait(false)
                        : TicketDiscussion.DefaultMaxComments;
                    ticket = await provider.ReadTicketAsync(BoardTaskService.RepoDescriptor(board, tenant, t.RepoOwner!, t.RepoName!, "main", pat), number, max, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or Octokit.ApiException or InvalidOperationException or TaskCanceledException)
                {
                    continue;
                }
                cached = (DateTimeOffset.UtcNow, ticket.Body ?? "", TicketDiscussion.MaintainerDigest(ticket.Comments, 1_500));
                _epicBodies[(board.Id, number)] = cached;
            }
            epics.Add(new OrchestratorEpic(number, t.Title, cached.Body) { Decisions = cached.Decisions });
        }
        return epics;
    }

    // False for a move no slot is free for. A fix is the exception: the agent may ask a person about it instead, and the sooner
    // they know the better.
    private static bool HasAChoice(AutopilotAction move, int freeSlots) =>
        freeSlots > 0 || !AutopilotPlanner.TakesSlot(move) || move is AutopilotAction.FixChecks;

    // Each stuck task's ticket is read (once) for a maintainer's reply to the agent's last question, and for what they wrote besides.
    // A task that waits with a question nobody answered yet is left out: there is nothing to decide about it, and it is never
    // asked about twice.
    private async Task<List<OrchestratorStuckTask>> WithAnswersAsync(List<OrchestratorStuckTask> stuck, HashSet<Guid> acknowledged,
        WorkspaceEntity board, string pat, IReadOnlyList<RemoteSessionEntity> sessions, ILookup<Guid, SessionRepoEntity> repos, IServiceProvider sp, CancellationToken ct)
    {
        var offered = new List<OrchestratorStuckTask>(stuck.Count);
        var onTracker = TicketWrites.Tracker(board) is not null;
        foreach (var task in stuck)
        {
            var session = sessions.First(s => s.Id == task.SessionId);
            var ticket = await ReadTicketAsync(board, pat, session, sp, ct).ConfigureAwait(false);
            var comments = ticket?.Comments ?? [];
            var waits = session.Status == "Blocked" ? OpenQuestion.Of(repos[session.Id]) : null;
            var answer = waits is not null ? PersonAnswers.To(waits.Question, session.BlockedAtUtc, comments, onTracker)
                : PersonAnswers.Latest(comments, Later(session.BlockedAtUtc, LastCoded(repos[session.Id])), onTracker);
            if (waits is not null && answer is null)
            {
                // The comments are there, but not who wrote them. (None at all: they couldn't be read this time.)
                if (comments.Count > 0 && ticket?.CommentsNote is { } note && _cannotAnswer.TryAdd(session.Id, true))
                {
                    log.Add(board.TenantId, board.Id, $"#{task.IssueNumber} waits for an answer, and one on its ticket wouldn't count. {note} Answer on Board › Tasks.");
                }
                continue;
            }
            if (answer is { Acknowledged: true }) { acknowledged.Add(session.Id); }
            offered.Add(task with
            {
                PersonAnswer = answer?.Text,
                Maintainers = WordsOn(ticket, repos[session.Id]),
                // An answer is worth one more attempt even when the automatic ones are used up. Only an answer: it is used up by it.
                RetriesLeft = answer is null ? task.RetriesLeft : Math.Max(1, task.RetriesLeft),
            });
        }
        return offered;
    }

    // Waiting tasks whose ticket can't tell a maintainer from anybody else (said once).
    private readonly ConcurrentDictionary<Guid, bool> _cannotAnswer = new();

    private static MaintainerWords? WordsOn(TicketContent? ticket, IEnumerable<SessionRepoEntity> changes)
    {
        var digest = TicketDiscussion.MaintainerDigest(ticket?.Comments, 1_500);
        return digest.Length == 0 ? null : new MaintainerWords(digest, LastCoded(changes));
    }

    private static DateTimeOffset? LastCoded(IEnumerable<SessionRepoEntity> changes) => changes.Max(c => c.CompletedAtUtc);

    private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) => a is null || b > a ? b : a;

    // The ticket's repo and number, when the task has a ticket.
    private static (WorkspaceDescriptor Repo, int Issue)? Ticket(WorkspaceEntity board, string pat, RemoteSessionEntity session) =>
        session.IssueNumber is not { } issue || string.IsNullOrWhiteSpace(session.RepoOwner) || string.IsNullOrWhiteSpace(session.RepoName)
            ? null
            : (BoardTaskService.RepoDescriptor(board, board.TenantId, session.RepoOwner, session.RepoName, session.RepoDefaultBranch ?? "main", pat), issue);

    private static async Task<bool> CommentOnTicketAsync(WorkspaceEntity board, string pat, RemoteSessionEntity session, string body, IServiceProvider sp, CancellationToken ct) =>
        Ticket(board, pat, session) is { } t && await TicketWrites.CommentAsync(sp, board, t.Repo, t.Issue, body, ct).ConfigureAwait(false);

    private static async Task<bool> CloseTicketAsync(WorkspaceEntity board, string pat, RemoteSessionEntity session, string comment, IServiceProvider sp, CancellationToken ct) =>
        Ticket(board, pat, session) is { } t
        && await TicketWrites.CloseAsync(sp, board, t.Repo, t.Issue, comment, ct).ConfigureAwait(false);

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _supersededSweep = new();

    /// <summary>
    /// An attempt that ended without AgentOS learning its pull request (a run cut short after it pushed) left that PR
    /// open, and the next attempt opened another on a fresh branch: two PRs for one ticket (seen on the lab: #53 next to
    /// the merged #56, #54 next to #55). Every 10 minutes per board, an open PR on an AgentOS attempt branch
    /// (issue-N-ai-fix…) is closed as superseded when AgentOS knows a newer PR for the same ticket. Only attempt
    /// branches are touched; best-effort.
    /// </summary>
    private async Task CloseSupersededAsync(WorkspaceEntity board, string pat, IReadOnlyList<RemoteSessionEntity> sessions,
        ILookup<Guid, SessionRepoEntity> repos, IServiceProvider sp, CancellationToken ct)
    {
        if (_supersededSweep.TryGetValue(board.Id, out var last) && DateTimeOffset.UtcNow - last < TimeSpan.FromMinutes(10)) { return; }
        _supersededSweep[board.Id] = DateTimeOffset.UtcNow;
        var prs = sp.GetRequiredService<IPrCreationService>();
        // The pull request AgentOS tracks for each (repo, ticket): the one its task points at now.
        var current = new Dictionary<(string Owner, string Repo, int Issue), (int Pr, SessionRepoEntity Repo)>();
        var tracked = sessions.Where(s => s.IssueNumber.HasValue)
            .SelectMany(s => repos[s.Id].Where(r => r.Status is not "Failed" && PrNumber(r.PrUrl).HasValue)
                .Select(r => (Issue: s.IssueNumber.GetValueOrDefault(), Pr: PrNumber(r.PrUrl).GetValueOrDefault(), Repo: r)));
        foreach (var t in tracked) { current.TryAdd((t.Repo.Owner, t.Repo.Repo, t.Issue), (t.Pr, t.Repo)); }
        foreach (var repo in current.Values.Select(c => c.Repo).DistinctBy(r => (r.Owner, r.Repo)))
        {
            var desc = BoardTaskService.RepoDescriptor(board, board.TenantId, repo.Owner, repo.Repo, repo.DefaultBranch, pat);
            foreach (var open in await prs.ListOpenPullRequestsAsync(desc, "issue-", ct).ConfigureAwait(false))
            {
                if (PersonAnswers.TicketOfAttemptBranch(open.HeadBranch) is not { } issue
                    || !current.TryGetValue((repo.Owner, repo.Repo, issue), out var known) || known.Pr == open.Number)
                {
                    continue;
                }
                var closed = await prs.CloseAsync(desc, open.Number, SupersededComment(known.Pr, issue), ct).ConfigureAwait(false);
                if (closed) { log.Add(board.TenantId, board.Id, $"Closed PR #{open.Number}: an earlier attempt at #{issue}, superseded by #{known.Pr}."); }
            }
        }
    }

    // Tasks that stopped: couldn't finish, or blocked for a person — plus those the rules give up on this very pass. Only the
    // ones a retry could run now (`sessions` holds no task whose computer is away).
    // Work a plan limit or a missing computer cut short isn't stuck (it resumes by rule), so no retry is spent on it. A task a person
    // stopped isn't either: "Nothing more will happen" until they try it again.
    private List<OrchestratorStuckTask> StuckTasks(IReadOnlyList<BoardTicket> tickets, IReadOnlyList<PlanTicket> planTickets,
        IReadOnlyList<RemoteSessionEntity> sessions, ILookup<Guid, SessionRepoEntity> repos, IReadOnlyList<AutopilotAction> candidates,
        AutopilotLimits limits)
    {
        var openTickets = planTickets.Where(t => t.Open).Select(t => t.Number).ToHashSet();
        var titles = tickets.Where(t => t.Number.HasValue).GroupBy(t => t.Number.GetValueOrDefault()).ToDictionary(g => g.Key, g => g.First().Title);
        var stuck = new List<OrchestratorStuckTask>();
        foreach (var s in sessions.Where(s => s.Status is "Failed" or "Blocked" && !workflows.IsRunning(s.TenantId, s.Id)
                     && s.IssueNumber.HasValue && openTickets.Contains(s.IssueNumber.GetValueOrDefault())
                     && !(s.Status == "Failed" && (CutShortByPlanLimit(s, repos) || ResumesWhenConnected(s, repos) || TaskFailure.IsStopped(s.Error)))))
        {
            var issue = s.IssueNumber.GetValueOrDefault();
            var why = string.Join(" | ", repos[s.Id].Select(r => r.Error).Prepend(s.Error).Where(e => !string.IsNullOrWhiteSpace(e)).Distinct());
            stuck.Add(new OrchestratorStuckTask(s.Id, issue, titles.GetValueOrDefault(issue, s.Title),
                $"{(s.Status == "Failed" ? "Couldn't finish" : "Waiting for a person")}: {(why.Length == 0 ? "no reason recorded" : why)}",
                RetriesLeft(s.FixRounds, limits)));
        }
        foreach (var n in candidates.OfType<AutopilotAction.NeedsPerson>().Where(n => stuck.All(s => s.SessionId != n.SessionId)))
        {
            if (sessions.FirstOrDefault(x => x.Id == n.SessionId) is not { } s) { continue; }
            var findings = string.Join(" | ", repos[s.Id].Select(r => r.Error).Where(e => !string.IsNullOrWhiteSpace(e)).Distinct());
            stuck.Add(new OrchestratorStuckTask(s.Id, n.IssueNumber, titles.GetValueOrDefault(n.IssueNumber, s.Title),
                $"{n.Reason} {findings}".Trim(), RetriesLeft(s.FixRounds, limits)));
        }
        return stuck;
    }

    // The board as the agent reads it: tickets with their dependencies, tasks with each proposed change's state.
    internal static string Snapshot(IReadOnlyList<BoardTicket> tickets, IReadOnlyList<PlanTicket> planTickets,
        IReadOnlyList<PlanTask> planTasks, IReadOnlyList<RemoteSessionEntity> sessions)
    {
        var sb = new StringBuilder();
        var plan = planTickets.ToDictionary(t => t.Number);
        sb.Append("Tickets:\n");
        foreach (var t in tickets.Where(t => t.Number.HasValue).OrderBy(t => t.Number))
        {
            var number = t.Number.GetValueOrDefault();
            var p = plan.GetValueOrDefault(number);
            sb.Append('#').Append(t.Number).Append(' ').Append(p?.Open == false ? "[closed]" : "[open]")
              .Append(" [").Append(string.Join(", ", t.Labels)).Append(']');
            if (p is { DependsOn.Count: > 0 }) { sb.Append(" depends on ").Append(string.Join(", ", p.DependsOn.Select(d => "#" + d))); }
            if (p is { HasLiveTask: true }) { sb.Append(" (has a task)"); }
            sb.Append(" — ").Append(t.Title).Append('\n');
        }
        sb.Append("\nTasks in progress:\n");
        foreach (var task in planTasks)
        {
            sb.Append('#').Append(task.IssueNumber).Append(' ').Append(task.Status).Append(", fix rounds used ").Append(task.FixRounds);
            // Its ticket flow leaves steps out: the agent must not expect (or ask for) a review or test it won't get.
            if (task.Flow.Skipped.Count > 0) { sb.Append(", ticket flow ").Append(task.Flow.Summary); }
            if (task.Flow.Runs(TicketStepKind.Design)) { sb.Append(", design ").Append(task.Design); }
            sb.Append('\n');
            foreach (var c in task.OpenChanges)
            {
                sb.Append("  PR #").Append(c.PrNumber).Append(": checks ").Append(c.Checks).Append(", review ").Append(c.Review)
                  .Append(", testing ").Append(c.Testing).Append(", merge ").Append(c.Merge);
                if (!string.IsNullOrWhiteSpace(c.Findings)) { sb.Append(", findings: ").Append(Short(c.Findings, 400)); }
                if (!string.IsNullOrWhiteSpace(c.FailedReport)) { sb.Append(", failed checks: ").Append(Short(c.FailedReport, 400)); }
                sb.Append('\n');
            }
        }
        foreach (var s in sessions.Where(s => s.Status is "Failed" or "Blocked"))
        {
            sb.Append('#').Append(s.IssueNumber).Append(' ').Append(s.Status).Append(": ").Append(Short(s.Error ?? "", 300)).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>The comment that asks a person a question on a ticket — signed, so the agents' view of the ticket's discussion
    /// (<see cref="TicketDiscussion"/>) keeps it only as context for the answer, never as a person's word.</summary>
    internal static string QuestionComment(string question) =>
        $"{TicketDiscussion.QuestionHeading}\n\n{question}\n\n<sub>Asked by the AgentOS.NET Orchestrator agent. A maintainer can answer here or on Board › Tasks; Autopilot goes on with the answer.</sub>\n";

    /// <summary>The comment on an earlier attempt's pull request that a newer one replaces.</summary>
    internal static string SupersededComment(int newerPr, int issue) =>
        $"Superseded by #{newerPr} — a later attempt at #{issue}.\n\n<sub>Closed by the AgentOS.NET Orchestrator: an earlier attempt's pull request that a newer one replaces.</sub>\n";

    internal static string Signature(IEnumerable<string> moves, IEnumerable<string> stuck, int freeSlots)
    {
        var text = string.Join('\n', moves.Order(StringComparer.Ordinal)) + "\n--\n" + string.Join('\n', stuck.Order(StringComparer.Ordinal))
            + "\n--\n" + freeSlots.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static string KindOf(AutopilotAction a) => a switch
    {
        AutopilotAction.StartTicket => "start",
        AutopilotAction.ResumeTask => "resume",
        AutopilotAction.FixChecks => OrchestratorMove.Fix,
        AutopilotAction.RunReview => "review",
        AutopilotAction.RunTests => "test",
        AutopilotAction.RunDesign => "design",
        AutopilotAction.Merge => "merge",
        AutopilotAction.UpdateBranch => "update-branch",
        _ => "other",
    };

    private static int IssueOf(AutopilotAction a) => a switch
    {
        AutopilotAction.StartTicket x => x.Number,
        AutopilotAction.ResumeTask x => x.IssueNumber,
        AutopilotAction.FixChecks x => x.IssueNumber,
        AutopilotAction.RunReview x => x.IssueNumber,
        AutopilotAction.RunTests x => x.IssueNumber,
        AutopilotAction.RunDesign x => x.IssueNumber,
        AutopilotAction.Merge x => x.IssueNumber,
        AutopilotAction.UpdateBranch x => x.IssueNumber,
        AutopilotAction.NeedsPerson x => x.IssueNumber,
        AutopilotAction.RequestApproval x => x.IssueNumber,
        _ => 0,
    };

    private static string Short(string s, int max = 160)
    {
        var one = s.Replace('\n', ' ').Trim();
        return one.Length <= max ? one : one[..max] + "…";
    }
}
