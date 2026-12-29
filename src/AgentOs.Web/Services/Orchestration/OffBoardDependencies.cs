// AgentOs.Web/Services/Orchestration/OffBoardDependencies.cs
// A ticket may depend on something the board doesn't show: a pull request ("Depends on #130"), an issue nobody added to
// the project, a finished ticket the tracker's filter hides. The planner counts only what is on the board, so such a
// ticket waited forever and nothing said why. This asks the ticket's own source instead.

using System.Collections.Concurrent;

namespace AgentOs.Web.Services.Orchestration;

/// <summary>Drops the dependencies that are done although they aren't on the board. Done is remembered for good (a ticket
/// that starts because of it isn't stopped again), anything else is asked again after a while.</summary>
internal sealed class OffBoardDependencies(TimeProvider clock)
{
    /// <summary>How long "not done yet" holds before the source is asked again.</summary>
    internal static readonly TimeSpan AskAgainAfter = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<(Guid Board, string Repo, int Number), (DateTimeOffset At, bool Done)> _seen = new();

    /// <summary>The dependencies the ticket still waits for: every one on the board (the planner knows their state), and
    /// the others unless <paramref name="isDone"/> says they are done. One that doesn't exist, or can't be read, still
    /// holds the ticket — starting work before what it needs is the worse mistake.</summary>
    /// <param name="boardId">The board.</param>
    /// <param name="repo">The repository the numbers belong to (<c>owner/name</c>).</param>
    /// <param name="dependsOn">The numbers the ticket names.</param>
    /// <param name="onBoard">The numbers the board lists.</param>
    /// <param name="isDone">Asks the ticket's source; null when it can't tell.</param>
    /// <param name="ct">Cancels the pass.</param>
    public async Task<IReadOnlyList<int>> WaitsForAsync(Guid boardId, string repo, IReadOnlyList<int> dependsOn, IReadOnlySet<int> onBoard,
        Func<int, CancellationToken, Task<bool?>> isDone, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dependsOn);
        ArgumentNullException.ThrowIfNull(onBoard);
        ArgumentNullException.ThrowIfNull(isDone);
        if (dependsOn.All(onBoard.Contains)) { return dependsOn; }
        // One at a time, in the ticket's order: a source is a rate-limited web API.
        return await dependsOn.ToAsyncEnumerable()
            .Where(async (number, token) => onBoard.Contains(number) || !await DoneAsync((boardId, repo, number), isDone, token).ConfigureAwait(false))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    private async Task<bool> DoneAsync((Guid Board, string Repo, int Number) key, Func<int, CancellationToken, Task<bool?>> isDone, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (_seen.TryGetValue(key, out var seen) && (seen.Done || now - seen.At < AskAgainAfter)) { return seen.Done; }
        bool done;
        try
        {
            done = await isDone(key.Number, ct).ConfigureAwait(false) == true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is HttpRequestException or Octokit.ApiException or InvalidOperationException or TaskCanceledException or System.Text.Json.JsonException)
        {
            // The source didn't answer: not remembered, so the next pass asks again.
            return false;
        }
        _seen[key] = (now, done);
        return done;
    }
}
