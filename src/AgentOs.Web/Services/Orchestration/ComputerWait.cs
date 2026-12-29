// Autopilot waits for the member's computer, board by board: when the team's agents run on a paired computer and none is
// connected (it sleeps, or the server came back from an update before it did), a pass starts nothing and sends nothing
// back to the AI — such a run fails within seconds, and a retry of it used to cost the ticket a fix round. Merging,
// updating branches and reading the board go on: they need no computer. The Autopilot activity gets ONE plain line when
// the wait starts and one when it ends; Board › Autopilot shows it meanwhile. A run the computer left behind is picked up
// again by the planner (AutopilotAction.ResumeTask).

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Configuration;
using AgentOs.Modules.Pipeline.Agents;

namespace AgentOs.Web.Services.Orchestration;

/// <summary>Which boards wait for their member's computer. Thread-safe.</summary>
public sealed class ComputerWait
{
    /// <summary>What the Autopilot activity and Board › Autopilot say while a board waits.</summary>
    public const string Sentence =
        "Your computer isn't connected, so Autopilot waits for it. Open the AgentOS.NET helper on your computer — nothing is lost.";

    internal const string Back = "Your computer is connected again — Autopilot carries on where it stopped.";

    private readonly ConcurrentDictionary<Guid, bool> _waiting = new();

    /// <summary>The line to log for this pass over <paramref name="boardId"/>, if any: once when the wait starts, once when
    /// the computer is back.</summary>
    /// <param name="boardId">The board.</param>
    /// <param name="waits">Work is held because no computer is connected.</param>
    /// <param name="connected">A computer of the member is connected.</param>
    public string? Observe(Guid boardId, bool waits, bool connected)
    {
        if (waits) { return _waiting.TryAdd(boardId, true) ? Sentence : null; }
        return _waiting.TryRemove(boardId, out _) && connected ? Back : null;
    }

    /// <summary>True while Autopilot holds work on the board until a computer connects.</summary>
    public bool IsWaiting(Guid boardId) => _waiting.ContainsKey(boardId);

    /// <summary>True when the tenant's Coding agent runs on a paired computer: the provider forced for every agent, else the
    /// one its profile names (Settings › Agent profiles) — what <c>LlmClientFactory</c> resolves for its run.</summary>
    public static async Task<bool> CodingNeedsComputerAsync(ISettings settings, IAgentProfiles profiles, string tenantId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(profiles);
        var provider = await settings.GetStringAsync(AppConfigKeys.LlmForceProvider, tenantId, null, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(provider))
        {
            provider = (await profiles.ResolveAsync(AgentRoles.IssueWork, new AgentsOptions().IssueWork, ct).ConfigureAwait(false)).Provider;
        }
        return string.Equals(provider.Trim(), "RemoteAgent", StringComparison.OrdinalIgnoreCase);
    }
}
