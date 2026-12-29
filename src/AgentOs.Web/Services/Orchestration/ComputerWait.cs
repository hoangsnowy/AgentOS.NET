// Autopilot waits for the computer its agents work on, board by board. Every agent of a ticket needs one: the Coding agent
// runs there (its CLI, or shell commands a server-side model sends), and the Reviewer, Testing and Designer agents too. With
// none connected (it sleeps, or the server came back from an update before it did) a run fails within seconds, and sending a
// change back used to cost the ticket a fix round. So no agent starts until a computer is there; merging, updating branches
// and reading the board go on. The Autopilot activity gets ONE line when the wait starts and one when the computer is back;
// Board › Autopilot shows it meanwhile. A run that found no computer is picked up again (AutopilotAction.ResumeTask).

using System;
using System.Collections.Concurrent;

namespace AgentOs.Web.Services.Orchestration;

/// <summary>Which boards wait for a computer. Thread-safe.</summary>
public sealed class ComputerWait
{
    /// <summary>What the Autopilot activity and Board › Autopilot say while a board waits.</summary>
    public const string Sentence = "The computer some of this work runs on isn't connected, so that work waits. "
        + "Open the AgentOS.NET helper there (Board › Computers shows which ones are paired) — nothing is lost.";

    internal const string Back = "The computer is connected again — Autopilot carries on where it stopped.";

    /// <summary>What a run cut short by a server restart is marked with while its computer is away — read by
    /// <see cref="TaskFailure.IsOfflineComputer"/>, so it resumes like a run that found no computer.</summary>
    internal const string CutShort = "No remote dev runner connected: the server restarted while the computer was away.";

    // Announced boards; true while something waits right now. An entry stays until the computer is back, so work that comes
    // and goes in between doesn't repeat the line.
    private readonly ConcurrentDictionary<Guid, bool> _boards = new();

    /// <summary>The line to log for this pass over <paramref name="boardId"/>, if any.</summary>
    /// <param name="boardId">The board.</param>
    /// <param name="waits">Work is held because its computer isn't connected.</param>
    /// <param name="connected">The computer of the board's Autopilot member is connected.</param>
    public string? Observe(Guid boardId, bool waits, bool connected)
    {
        if (waits)
        {
            if (_boards.TryAdd(boardId, true)) { return Sentence; }
            _boards[boardId] = true;
            return null;
        }
        if (connected) { return _boards.TryRemove(boardId, out _) ? Back : null; }
        Hide(boardId);
        return null;
    }

    /// <summary>A pass that couldn't read the board says nothing about waiting: Board › Autopilot stops showing it.</summary>
    public void Hide(Guid boardId) => _boards.TryUpdate(boardId, false, true);

    /// <summary>True while Autopilot holds work on the board until a computer connects.</summary>
    public bool IsWaiting(Guid boardId) => _boards.GetValueOrDefault(boardId);
}
