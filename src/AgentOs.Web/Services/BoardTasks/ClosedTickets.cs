// A person finished what a stopped task was waiting for: they merged its pull request themselves, or closed the ticket. The
// task used to stay Blocked (or Failed) for good — tickets that depend on it started, but the Board and the Orchestrator
// agent kept listing it as stuck. Autopilot now takes the closed ticket as the answer.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Workspaces;
using AgentOs.Modules.Sessions.Persistence;
using AgentOs.Modules.Sessions.Persistence.Entities;

namespace AgentOs.Web.Services.BoardTasks;

/// <summary>What happens to a stopped task whose ticket is closed.</summary>
internal static class ClosedTickets
{
    /// <summary>Settle <paramref name="task"/>: Merged when every pull request it proposed is in, else Closed (a pull request
    /// that is still open is left as it is). Returns the line for Autopilot's activity, or null when a pull request's state
    /// can't be read now — the next pass tries again.</summary>
    internal static async Task<string?> SettleAsync(IPrCreationService prs, ISessionRepository sessions, RemoteSessionEntity task,
        IReadOnlyList<SessionRepoEntity> repos, Func<SessionRepoEntity, WorkspaceDescriptor> describe, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prs);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(repos);
        ArgumentNullException.ThrowIfNull(describe);
        var merged = new List<(SessionRepoEntity Repo, int? Number)>();
        foreach (var repo in repos)
        {
            var number = BoardTaskService.PrNumber(repo.PrUrl);
            if (repo.Status == "Merged") { merged.Add((repo, number)); continue; }
            var state = number is { } n ? await prs.GetStateAsync(describe(repo), n, ct).ConfigureAwait(false) : PrState.Closed;
            if (state == PrState.Unknown) { return null; }
            if (state == PrState.Merged) { merged.Add((repo, number)); }
        }
        foreach (var (repo, _) in merged.Where(m => m.Repo.Status != "Merged"))
        {
            await sessions.UpdateRepoRunResultAsync(task.TenantId, repo.Id, "Merged", repo.BranchName, repo.PrUrl, null, ct).ConfigureAwait(false);
        }
        if (repos.Count > 0 && merged.Count == repos.Count)
        {
            await sessions.RecomputeSessionStatusForTenantAsync(task.TenantId, task.Id, ct).ConfigureAwait(false);
            var numbers = string.Join(", ", merged.Where(m => m.Number.HasValue).Select(m => $"PR #{m.Number}"));
            return $"#{task.IssueNumber} is done: a person merged {(numbers.Length == 0 ? "its change" : numbers)}.";
        }
        foreach (var repo in repos.Except(merged.Select(m => m.Repo)))
        {
            await sessions.UpdateRepoRunResultAsync(task.TenantId, repo.Id, "Closed", repo.BranchName, repo.PrUrl, null, ct).ConfigureAwait(false);
        }
        await sessions.UpdateRunResultAsync(task.TenantId, task.Id, "Closed", task.PrUrl, null, ct).ConfigureAwait(false);
        return $"Closed the task for #{task.IssueNumber}: its ticket is closed.";
    }
}
