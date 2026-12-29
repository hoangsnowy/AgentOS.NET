// A person finished what a stopped task was waiting for: they merged its pull request themselves, or closed the ticket. The
// task used to stay Blocked (or Failed) for good — tickets that depend on it started, but the Board and the Orchestrator
// agent kept listing it as stuck.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Workspaces;
using AgentOs.Modules.Sessions.Persistence;
using AgentOs.Modules.Sessions.Persistence.Entities;

namespace AgentOs.Web.Services.BoardTasks;

/// <summary>What happened to a stopped task without Autopilot.</summary>
/// <param name="Line">The line for Autopilot's activity.</param>
/// <param name="Merged">Every change it proposed is merged (else its ticket was closed without them).</param>
internal sealed record StoppedTaskOutcome(string Line, bool Merged);

/// <summary>Settles stopped tasks (Blocked or Failed) a person finished.</summary>
internal static class StoppedTasks
{
    /// <summary>
    /// Merged when every change of <paramref name="task"/> is merged, whatever its ticket says; Closed when its ticket is closed
    /// and none is (an open pull request is left as it is). Null leaves the task alone: nothing happened, a pull request can't be
    /// read now, or only a part is merged — the rest is still somebody's to finish.
    /// </summary>
    internal static async Task<StoppedTaskOutcome?> SettleAsync(IPrCreationService prs, ISessionRepository sessions, RemoteSessionEntity task,
        IReadOnlyList<SessionRepoEntity> repos, bool ticketClosed, Func<SessionRepoEntity, WorkspaceDescriptor> describe, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prs);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(repos);
        ArgumentNullException.ThrowIfNull(describe);
        // Open ticket and a repository without a pull request: nothing a person could have finished (and nothing to ask).
        if (!ticketClosed && (repos.Count == 0 || repos.Any(r => r.Status != "Merged" && BoardTaskService.PrNumber(r.PrUrl) is null))) { return null; }
        var merged = new List<SessionRepoEntity>();
        foreach (var repo in repos)
        {
            var state = repo.Status == "Merged" ? PrState.Merged
                : BoardTaskService.PrNumber(repo.PrUrl) is { } n ? await prs.GetStateAsync(describe(repo), n, ct).ConfigureAwait(false)
                : PrState.Closed;
            if (state == PrState.Unknown) { return null; }
            if (state == PrState.Merged) { merged.Add(repo); }
        }
        if (repos.Count > 0 && merged.Count == repos.Count)
        {
            foreach (var repo in merged.Where(r => r.Status != "Merged"))
            {
                await sessions.UpdateRepoRunResultAsync(task.TenantId, repo.Id, "Merged", repo.BranchName, repo.PrUrl, null, ct).ConfigureAwait(false);
            }
            await sessions.RecomputeSessionStatusForTenantAsync(task.TenantId, task.Id, ct).ConfigureAwait(false);
            return new($"#{task.IssueNumber} is done: {string.Join(", ", merged.Select(r => $"PR #{BoardTaskService.PrNumber(r.PrUrl)}"))} "
                + $"{(merged.Count == 1 ? "was" : "were")} merged outside Autopilot.", true);
        }
        if (!ticketClosed || merged.Count > 0) { return null; }
        foreach (var repo in repos)
        {
            await sessions.UpdateRepoRunResultAsync(task.TenantId, repo.Id, "Closed", repo.BranchName, repo.PrUrl, null, ct).ConfigureAwait(false);
        }
        await sessions.UpdateRunResultAsync(task.TenantId, task.Id, "Closed", task.PrUrl, null, ct).ConfigureAwait(false);
        return new($"Closed the task for #{task.IssueNumber}: its ticket is closed.", false);
    }
}
