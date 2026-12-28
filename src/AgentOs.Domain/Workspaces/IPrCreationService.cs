// M5 — domain seam for creating a PR from an already-pushed branch. The runner pushes the branch;
// the server creates the PR via the source-control API. Implemented by Integration module.

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AgentOs.Domain.Workspaces;

/// <summary>Result of <see cref="IPrCreationService.CreateFromBranchAsync"/>.</summary>
/// <param name="Ok">True when the PR was created successfully.</param>
/// <param name="Number">PR number assigned by the provider. Null on failure.</param>
/// <param name="HtmlUrl">Browser URL of the created PR. Null on failure.</param>
/// <param name="Error">Failure reason; null when <see cref="Ok"/> is true.</param>
public sealed record PrCreationResult(bool Ok, int? Number, string? HtmlUrl, string? Error);

/// <summary>The combined state of a pull request's checks on its latest commit.</summary>
public enum PrChecksState
{
    /// <summary>No checks reported (none configured, or not started yet).</summary>
    None,
    /// <summary>At least one check still running, none failed.</summary>
    Pending,
    /// <summary>At least one check failed, timed out or was cancelled.</summary>
    Failed,
    /// <summary>Every check completed successfully (or was skipped/neutral).</summary>
    Passed,
}

/// <summary>Whether a pull request can merge into its base as it stands.</summary>
public enum PrMergeState
{
    /// <summary>Not computed yet, or not known.</summary>
    Unknown,
    /// <summary>Up to date and mergeable.</summary>
    Clean,
    /// <summary>Its base moved on; no conflicts — the branch only needs updating.</summary>
    Behind,
    /// <summary>It conflicts with its base.</summary>
    Conflicts,
    /// <summary>It was closed without merging: nothing on it can go further.</summary>
    Closed,
}

/// <summary>Where an opened pull request stands now (<see cref="IPrCreationService.GetStateAsync"/>).</summary>
public enum PrState
{
    /// <summary>Not known — unsupported provider, network or API failure.</summary>
    Unknown,
    /// <summary>Open, waiting for review.</summary>
    Open,
    /// <summary>Merged into its base branch.</summary>
    Merged,
    /// <summary>Closed without merging.</summary>
    Closed,
}

/// <summary>
/// Creates a pull request from an already-pushed branch in the workspace's repository.
/// PAT comes from <see cref="WorkspaceDescriptor.AccessToken"/> — never from tenant-global settings.
/// </summary>
public interface IPrCreationService
{
    /// <summary>Open a (ready) pull request from the pushed <paramref name="branch"/> into the workspace's default branch.
    /// Refused when <paramref name="branch"/> IS the default branch (repo safety, E1.5).</summary>
    Task<PrCreationResult> CreateFromBranchAsync(
        WorkspaceDescriptor workspace,
        string branch,
        string title,
        string body,
        CancellationToken ct = default);

    /// <summary>Same, opened as a draft when <paramref name="draft"/> is set (the approval policy's "draft pull requests").
    /// A provider that can't open drafts refuses rather than opening a ready one (fail closed).</summary>
    Task<PrCreationResult> CreateFromBranchAsync(
        WorkspaceDescriptor workspace,
        string branch,
        string title,
        string body,
        bool draft,
        CancellationToken ct = default) =>
        draft
            ? Task.FromResult(new PrCreationResult(false, null, null, "This provider can't open draft pull requests, and the approval policy asks for drafts."))
            : CreateFromBranchAsync(workspace, branch, title, body, ct);

    /// <summary>The current state of pull request <paramref name="number"/> — so a task whose change was merged
    /// stops reading "Ready for review". Never throws; <see cref="PrState.Unknown"/> when it can't tell.</summary>
    Task<PrState> GetStateAsync(WorkspaceDescriptor workspace, int number, CancellationToken ct = default) =>
        Task.FromResult(PrState.Unknown);

    /// <summary>The failed checks of pull request <paramref name="number"/>'s latest commit — name, summary and the tail of
    /// each log — as plain text for the agent to fix (Board › Ask for changes › Fix the failing checks). Empty when nothing
    /// failed or the provider can't tell. Never throws.</summary>
    Task<string> GetFailedChecksAsync(WorkspaceDescriptor workspace, int number, CancellationToken ct = default) =>
        Task.FromResult(string.Empty);

    /// <summary>The combined state of pull request <paramref name="number"/>'s checks. Never throws; None when unknown.</summary>
    Task<PrChecksState> GetChecksStateAsync(WorkspaceDescriptor workspace, int number, CancellationToken ct = default) =>
        Task.FromResult(PrChecksState.None);

    /// <summary>Whether pull request <paramref name="number"/> can merge as it stands. Never throws; Unknown when it can't tell.</summary>
    Task<PrMergeState> GetMergeStateAsync(WorkspaceDescriptor workspace, int number, CancellationToken ct = default) =>
        Task.FromResult(PrMergeState.Unknown);

    /// <summary>Bring a behind pull request up to date with its base (the provider merges the base into the branch).
    /// Null on success, else the reason.</summary>
    Task<string?> UpdateBranchAsync(WorkspaceDescriptor workspace, int number, CancellationToken ct = default) =>
        Task.FromResult<string?>("Updating a branch is not supported for this provider.");

    /// <summary>True when <paramref name="branch"/> exists on the remote. Null when it couldn't be checked.</summary>
    Task<bool?> BranchExistsAsync(WorkspaceDescriptor workspace, string branch, CancellationToken ct = default) =>
        Task.FromResult<bool?>(null);

    /// <summary>The commit SHA <paramref name="branch"/> points at on the remote. Null when the branch doesn't exist or it
    /// couldn't be checked (a provider that can't tell, e.g. Azure DevOps). Never throws.</summary>
    Task<string?> GetBranchHeadAsync(WorkspaceDescriptor workspace, string branch, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    /// <summary>Replace pull request <paramref name="number"/>'s description — a fix round's updated description from the
    /// Coding agent. Never throws; false when it couldn't (or the provider can't).</summary>
    Task<bool> UpdateBodyAsync(WorkspaceDescriptor workspace, int number, string body, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>Post a comment on pull request <paramref name="number"/> (the Testing agent's evidence). Never throws.</summary>
    Task<bool> CommentAsync(WorkspaceDescriptor workspace, int number, string body, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>Squash-merge pull request <paramref name="number"/> and delete its branch. Null on success, else the reason.
    /// Refuses (with the reason) a merge from the default branch, and a merge the base branch's protection — required
    /// reviews, code owners, required checks — would refuse (repo safety, E1.5). A draft is marked ready first.</summary>
    Task<string?> MergeAsync(WorkspaceDescriptor workspace, int number, CancellationToken ct = default) =>
        Task.FromResult<string?>("Merging is not supported for this provider.");

    /// <summary>The comments on issue (or pull request) <paramref name="number"/>, oldest first. Empty when unavailable.</summary>
    Task<IReadOnlyList<TicketComment>> ListCommentsAsync(WorkspaceDescriptor workspace, int number, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TicketComment>>([]);

    /// <summary>The repository's open pull requests whose head branch starts with <paramref name="headPrefix"/>.</summary>
    Task<IReadOnlyList<OpenPullRequest>> ListOpenPullRequestsAsync(WorkspaceDescriptor workspace, string headPrefix, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<OpenPullRequest>>([]);

    /// <summary>Close issue or pull request <paramref name="number"/> after posting <paramref name="comment"/>. Never throws.</summary>
    Task<bool> CloseAsync(WorkspaceDescriptor workspace, int number, string comment, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>The repository-relative paths pull request <paramref name="number"/> changes (a rename counts with both
    /// names). Null when it can't tell (a provider that can't, a network or API failure). Never throws.</summary>
    Task<IReadOnlyList<string>?> ListChangedFilesAsync(WorkspaceDescriptor workspace, int number, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<string>?>(null);
}

/// <summary>A comment on an issue or pull request.</summary>
public sealed record TicketComment(string Author, string Body, System.DateTimeOffset CreatedAt);

/// <summary>An open pull request and the branch it comes from.</summary>
public sealed record OpenPullRequest(int Number, string HeadBranch, string HtmlUrl);
