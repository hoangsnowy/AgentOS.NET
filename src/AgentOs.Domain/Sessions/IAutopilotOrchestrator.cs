// The Orchestrator agent: the project-level decision maker of Autopilot. Each time a board's state changes it reads
// the whole picture — tickets and their dependencies, every task and proposed change, failures, findings, free
// computer slots, recent history — and decides what happens next, with its reasons. It chooses only among moves the
// rules allow (the "legal moves": nothing untested is merged, no ticket starts before what it depends on, slots are
// capped), and it handles what the rules alone can't: retrying a failed task with guidance, and asking a person one
// precise question instead of a flat "needs a person".

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AgentOs.Domain.Sessions;

/// <summary>What the maintainers wrote on a task's ticket, for the agent that decides about what was found: it may be just what is
/// missing.</summary>
/// <param name="Digest">Their comments, newest last (<see cref="AgentOs.Domain.Workspaces.TicketDiscussion.MaintainerDigest"/>).</param>
/// <param name="CodedUntil">When the task's last coding run ended.</param>
public sealed record MaintainerWords(string Digest, DateTimeOffset? CodedUntil);

/// <summary>A move the rules allow this pass, with its id (<c>M1</c>…) and what it does.</summary>
public sealed record OrchestratorMove(string Id, string Kind, int IssueNumber, string Description)
{
    /// <summary>The <see cref="Kind"/> of a move that sends a task's open findings back to the Coding agent.</summary>
    public const string Fix = "fix";

    /// <summary>For a <see cref="Fix"/> move: what the maintainers wrote on the ticket. Null when they wrote nothing.</summary>
    public MaintainerWords? Maintainers { get; init; }
}

/// <summary>A task that is stuck (couldn't finish, or out of automatic fix rounds) — the agent may retry it with
/// guidance or ask a person a question about it.</summary>
public sealed record OrchestratorStuckTask(Guid SessionId, int IssueNumber, string Title, string Situation, int RetriesLeft)
{
    /// <summary>A maintainer's reply to the agent's last question on this ticket, when there is one — new information
    /// that can justify one more retry, or closing the ticket when the person says so.</summary>
    public string? PersonAnswer { get; init; }

    /// <summary>What the maintainers wrote on the ticket. Null when they wrote nothing.</summary>
    public MaintainerWords? Maintainers { get; init; }
}

/// <summary>An open umbrella ticket (labelled for a person) the agent may close once its scope is fully delivered.</summary>
public sealed record OrchestratorEpic(int IssueNumber, string Title, string Body)
{
    /// <summary>The maintainer decisions in the epic's comments (<see cref="AgentOs.Domain.Workspaces.TicketDiscussion.MaintainerDigest"/>),
    /// newest last — a scope change written as a comment changes what "fully delivered" means. Empty when there are none.</summary>
    public string Decisions { get; init; } = string.Empty;
}

/// <summary>Everything the Orchestrator agent sees on one board.</summary>
/// <param name="Project">Board / repository name.</param>
/// <param name="Mode">Build or BuildAndMerge.</param>
/// <param name="Snapshot">Plain-text picture of the board: tickets (state, labels, depends-on), tasks and their changes.</param>
/// <param name="Moves">The legal moves this pass.</param>
/// <param name="Stuck">Stuck tasks it may retry with guidance or ask about. One that waits for an answer isn't among them.</param>
/// <param name="FreeSlots">Work slots free on the member's computer (start / fix / review / test take one each).</param>
/// <param name="RecentDecisions">The newest Autopilot log lines, newest first.</param>
public sealed record OrchestratorBrief(
    Guid BoardId,
    string TenantId,
    string MemberId,
    string Project,
    string Mode,
    string Snapshot,
    IReadOnlyList<OrchestratorMove> Moves,
    IReadOnlyList<OrchestratorStuckTask> Stuck,
    int FreeSlots,
    IReadOnlyList<string> RecentDecisions)
{
    /// <summary>Open umbrella tickets — closable by the agent once every piece of their scope is closed or merged.</summary>
    public IReadOnlyList<OrchestratorEpic> Epics { get; init; } = [];
}

/// <summary>A stuck task to run again, with what to do differently.</summary>
public sealed record OrchestratorRetry(int IssueNumber, string Guidance);

/// <summary>A question for a person about a task that is stuck, or that no agent can fix without them. It is posted on the ticket
/// and shown on the task, which waits for the answer.</summary>
public sealed record OrchestratorQuestion(int IssueNumber, string Question);

/// <summary>A ticket to close because a person's answer says it is done or no longer wanted.</summary>
public sealed record OrchestratorClose(int IssueNumber, string Reason);

/// <summary>The Orchestrator agent's decision. <see cref="Ran"/> is false when it couldn't decide (no computer,
/// timed out, unreadable answer) — Autopilot then follows the rules for this pass.</summary>
public sealed record OrchestratorDecision(
    bool Ran,
    string Reasoning,
    IReadOnlyList<string> MoveIds,
    IReadOnlyList<OrchestratorRetry> Retries,
    IReadOnlyList<OrchestratorQuestion> Questions,
    string? Error)
{
    /// <summary>Tickets to close — only ever ones a person answered about.</summary>
    public IReadOnlyList<OrchestratorClose> Closes { get; init; } = [];

    /// <summary>A decision that couldn't be made.</summary>
    public static OrchestratorDecision NotRun(string why) => new(false, string.Empty, [], [], [], why);
}

/// <summary>Decides what Autopilot does next on a board.</summary>
public interface IAutopilotOrchestrator
{
    /// <summary>Choose among <paramref name="brief"/>'s moves and handle its stuck tasks.</summary>
    Task<OrchestratorDecision> DecideAsync(OrchestratorBrief brief, CancellationToken ct = default);
}
