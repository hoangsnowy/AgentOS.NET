// A person closed a task's pull request without merging it: the change is refused, not waiting. The task used to go on as if
// nothing happened — the Reviewer and Testing agents commented on the closed pull request, and the next request to the AI
// counted as a follow-up and pushed to its branch, where nobody looks (VNChess #94 / PR #99, 2026-12-06).
//
// Now a request to the AI starts over on a new branch and opens a new pull request, and Autopilot stops a finished task
// whose pull request was closed and says why.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Domain.Workspaces;
using AgentOs.Modules.Sessions.Persistence;
using AgentOs.Modules.Sessions.Persistence.Entities;
using AgentOs.Web.Services.Orchestration;

namespace AgentOs.Web.Services.BoardTasks;

/// <summary>What happens to a task whose pull request was closed without merging.</summary>
internal static class ClosedPullRequests
{
    /// <summary>Why the task waits for a person, and what they can do.</summary>
    internal static string BlockedReason(int number) =>
        $"Pull request #{number} was closed without merging. Ask for changes to have the AI start again on a new branch; "
        + "to go on with the same pull request, reopen it first.";

    /// <summary>What the task's live feed says when a request to the AI can't continue a closed pull request.</summary>
    internal static string StartsOver(int number) =>
        $"Pull request #{number} was closed, so the AI starts again on a new branch and opens a new pull request.";

    /// <summary>Before a request to the AI: the repos whose pull request was closed forget it and its branch, so they start
    /// over (the request reaches the agent as guidance). One whose state can't be read keeps it, as before. Returns the
    /// numbers of the closed pull requests.</summary>
    internal static async Task<IReadOnlyList<int>> ForgetAsync(IPrCreationService prs, ISessionRepository sessions, string tenantId,
        IReadOnlyList<SessionRepoEntity> repos, Func<SessionRepoEntity, WorkspaceDescriptor> describe, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prs);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(repos);
        ArgumentNullException.ThrowIfNull(describe);
        var closed = new List<int>();
        foreach (var repo in repos)
        {
            if (BoardTaskService.PrNumber(repo.PrUrl) is not { } number
                || await prs.GetStateAsync(describe(repo), number, ct).ConfigureAwait(false) != PrState.Closed)
            {
                continue;
            }
            // A question the task waits with stays, with its answer, until a run has used it.
            var kept = OpenQuestion.In(repo.Error) is null ? null : repo.Error;
            await sessions.UpdateRepoRunResultAsync(tenantId, repo.Id, "Pending", null, null, kept, ct).ConfigureAwait(false);
            repo.Status = "Pending";
            repo.BranchName = null;
            repo.PrUrl = null;
            repo.Error = kept;
            closed.Add(number);
        }
        return closed;
    }

    /// <summary>A finished task whose pull request was closed: no agent goes on with it. It waits for a person, or it is simply
    /// over when a newer task took its ticket. Returns the line for Autopilot's activity.</summary>
    internal static async Task<string> SettleAsync(ISessionRepository sessions, RemoteSessionEntity task, SessionRepoEntity repo, int number,
        IEnumerable<RemoteSessionEntity> tasks, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(repo);
        if (IsSuperseded(task, tasks))
        {
            await sessions.UpdateRepoRunResultAsync(task.TenantId, repo.Id, "Closed", repo.BranchName, repo.PrUrl, null, ct).ConfigureAwait(false);
            await sessions.UpdateRunResultAsync(task.TenantId, task.Id, "Closed", task.PrUrl, null, ct).ConfigureAwait(false);
            return $"Closed the older task for #{task.IssueNumber}: a newer one took over its ticket.";
        }
        await sessions.UpdateRepoRunResultAsync(task.TenantId, repo.Id, "Blocked", repo.BranchName, repo.PrUrl, BlockedReason(number), ct).ConfigureAwait(false);
        await sessions.RecomputeSessionStatusForTenantAsync(task.TenantId, task.Id, ct).ConfigureAwait(false);
        return $"Stopped #{task.IssueNumber}: its pull request #{number} was closed without merging. It needs you.";
    }

    /// <summary>A newer task took over the ticket: Autopilot closed this one's pull request itself, so nobody is asked.</summary>
    internal static bool IsSuperseded(RemoteSessionEntity task, IEnumerable<RemoteSessionEntity> tasks)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(tasks);
        return task.IssueNumber is not null && tasks.Any(o => o.Id != task.Id && o.IssueNumber == task.IssueNumber && o.WorkspaceId == task.WorkspaceId
            && string.Equals(o.RepoOwner, task.RepoOwner, StringComparison.OrdinalIgnoreCase)
            && string.Equals(o.RepoName, task.RepoName, StringComparison.OrdinalIgnoreCase)
            && o.CreatedAtUtc > task.CreatedAtUtc && o.Status != "Closed");
    }
}
