// Session repository. Reads run as Dapper SQL over a raw connection (Dapper-only — no EF read fallback);
// EF owns writes + status updates. The real repo is registered only with a connection string (else the
// no-op repo), so the factory is always present in production; a null factory throws. TENANT SAFETY: the
// EF global query filter does not apply on the Dapper path, so every read carries an explicit
// `WHERE "TenantId" = @tenantId`. Columns are PascalCase (quoted); tables are sessions.sessions + session_repos.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Modules.Sessions.Persistence.Entities;
using AgentOs.SharedKernel.Identity;
using AgentOs.SharedKernel.Persistence;
using Dapper;
using Microsoft.EntityFrameworkCore;

namespace AgentOs.Modules.Sessions.Persistence.Repositories;

internal sealed class SessionRepository : ISessionRepository
{
    private readonly SessionsDbContext _db;
    private readonly ITenantContext _tenant;
    private readonly INpgsqlConnectionFactory? _conn;

    public SessionRepository(SessionsDbContext db, ITenantContext tenant, INpgsqlConnectionFactory? conn = null)
    {
        _db = db;
        _tenant = tenant;
        _conn = conn;
    }

    private INpgsqlConnectionFactory Conn =>
        _conn ?? throw new InvalidOperationException("SessionRepository reads require a database connection (Dapper-only; no EF fallback).");

    public async Task<IReadOnlyList<RemoteSessionEntity>> ListAsync(int limit = Page.DefaultLimit, int offset = 0, CancellationToken ct = default)
    {
        var lim = Page.ClampLimit(limit);
        var off = Page.ClampOffset(offset);
        const string sql = """
            SELECT * FROM sessions.sessions
            WHERE "TenantId" = @tenantId
            ORDER BY "CreatedAtUtc" DESC
            LIMIT @lim OFFSET @off
            """;
        return await QuerySessionsAsync(_tenant.TenantId, sql, new { tenantId = _tenant.TenantId, lim, off }, ct).ConfigureAwait(false);
    }

    public async Task<RemoteSessionEntity?> GetAsync(Guid id, CancellationToken ct = default)
    {
        const string sql = """SELECT * FROM sessions.sessions WHERE "Id" = @id AND "TenantId" = @tenantId""";
        // RLS (ADR-0012 stage 2): Dapper reads switch to the restricted role like the EF context — a plain connection
        // ran as the login user, which an owner login (Azure) sees nothing through once "no tenant" means nothing.
        await using var conn = await Conn.OpenForTenantAsync(_tenant.TenantId, ct).ConfigureAwait(false);
        return await conn.QueryFirstOrDefaultAsync<RemoteSessionEntity>(
            new CommandDefinition(sql, new { id, tenantId = _tenant.TenantId }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task AddAsync(RemoteSessionEntity session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.TenantId = _tenant.TenantId;
        _db.Sessions.Add(session);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> CloseAsync(Guid id, DateTimeOffset closedAtUtc, CancellationToken ct = default)
    {
        var row = await _db.Sessions.FirstOrDefaultAsync(s => s.Id == id && s.TenantId == _tenant.TenantId, ct).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }
        row.Status = "Closed";
        row.ClosedAtUtc = closedAtUtc;
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<RemoteSessionEntity>> ListForTenantAsync(string tenantId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT * FROM sessions.sessions
            WHERE "TenantId" = @tenantId
            ORDER BY "CreatedAtUtc" DESC
            """;
        return await QuerySessionsAsync(tenantId, sql, new { tenantId }, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<RemoteSessionEntity>> QuerySessionsAsync(string tenantId, string sql, object parms, CancellationToken ct)
    {
        await using var conn = await Conn.OpenForTenantAsync(tenantId, ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<RemoteSessionEntity>(
            new CommandDefinition(sql, parms, cancellationToken: ct)).ConfigureAwait(false);
        return rows.AsList();
    }

    public async Task AddForTenantAsync(RemoteSessionEntity session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        // Tenant-scoped write seam (caller stamps TenantId). Fail loudly on an empty value rather than persist
        // an orphan row that no tenant's query filter matches — a silent cross-tenant-isolation hole.
        if (string.IsNullOrWhiteSpace(session.TenantId))
        {
            throw new InvalidOperationException("RemoteSessionEntity.TenantId must be set before AddForTenantAsync.");
        }
        _db.Sessions.Add(session);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> CloseForTenantAsync(string tenantId, Guid id, DateTimeOffset closedAtUtc, CancellationToken ct = default)
    {
        var row = await _db.Sessions
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId, ct)
            .ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }
        row.Status = "Closed";
        row.ClosedAtUtc = closedAtUtc;
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> UpdateRunResultAsync(
        string tenantId, Guid id, string status, string? prUrl, string? errorMessage,
        CancellationToken ct = default)
    {
        var row = await _db.Sessions
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId, ct)
            .ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }
        var previous = row.Status;
        row.Status = status;
        StampBlocked(row, previous);
        row.PrUrl = prUrl;
        row.Error = errorMessage;
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    // ── Multi-repo ───────────────────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SessionRepoEntity>> ListReposForTenantAsync(string tenantId, Guid sessionId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT * FROM sessions.session_repos
            WHERE "TenantId" = @tenantId AND "SessionId" = @sessionId
            ORDER BY "Owner", "Repo"
            """;
        return await QueryReposAsync(tenantId, sql, new { tenantId, sessionId }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SessionRepoEntity>> ListAllReposForTenantAsync(string tenantId, CancellationToken ct = default)
    {
        const string sql = """SELECT * FROM sessions.session_repos WHERE "TenantId" = @tenantId""";
        return await QueryReposAsync(tenantId, sql, new { tenantId }, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SessionRepoEntity>> QueryReposAsync(string tenantId, string sql, object parms, CancellationToken ct)
    {
        await using var conn = await Conn.OpenForTenantAsync(tenantId, ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<SessionRepoEntity>(
            new CommandDefinition(sql, parms, cancellationToken: ct)).ConfigureAwait(false);
        return rows.AsList();
    }

    public async Task AddRepoForTenantAsync(SessionRepoEntity repo, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        if (string.IsNullOrWhiteSpace(repo.TenantId))
        {
            throw new InvalidOperationException("SessionRepoEntity.TenantId must be set before AddRepoForTenantAsync.");
        }
        _db.SessionRepos.Add(repo);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> UpdateRepoRunResultAsync(
        string tenantId, Guid sessionRepoId, string status, string? branchName, string? prUrl, string? errorMessage,
        CancellationToken ct = default)
    {
        var row = await _db.SessionRepos
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == sessionRepoId && r.TenantId == tenantId, ct)
            .ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }
        row.Status = status;
        row.BranchName = branchName;
        row.PrUrl = prUrl;
        row.Error = errorMessage;
        if (status is "Done" or "Failed")
        {
            row.CompletedAtUtc = DateTimeOffset.UtcNow;
        }
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task IncrementFixRoundsForTenantAsync(string tenantId, Guid sessionId, CancellationToken ct = default)
    {
        var session = await _db.Sessions.IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.TenantId == tenantId, ct).ConfigureAwait(false);
        if (session is null) { return; }
        session.FixRounds++;
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task SetTicketFlowVersionForTenantAsync(string tenantId, Guid sessionId, int version, CancellationToken ct = default)
    {
        var session = await _db.Sessions.IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.TenantId == tenantId, ct).ConfigureAwait(false);
        if (session is null) { return; }
        session.TicketFlowVersion = version;
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task MarkTicketAnswerForTenantAsync(string tenantId, Guid sessionId, DateTimeOffset answeredAt, CancellationToken ct = default)
    {
        var session = await _db.Sessions.IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.TenantId == tenantId, ct).ConfigureAwait(false);
        if (session is null || session.TicketAnswerAtUtc >= answeredAt) { return; }
        session.TicketAnswerAtUtc = answeredAt;
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    // A task that becomes Blocked (from anything else) is stamped then: a ticket answer must come after it.
    internal static void StampBlocked(RemoteSessionEntity session, string? previousStatus)
    {
        if (session.Status == "Blocked" && previousStatus != "Blocked") { session.BlockedAtUtc = DateTimeOffset.UtcNow; }
    }

    public async Task DecrementFixRoundsForTenantAsync(string tenantId, Guid sessionId, CancellationToken ct = default)
    {
        var session = await _db.Sessions.IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.TenantId == tenantId, ct).ConfigureAwait(false);
        if (session is null || session.FixRounds <= 0) { return; }
        session.FixRounds--;
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<DeliverySummary> GetDeliveryForTenantAsync(string tenantId, DateTimeOffset? since = null, CancellationToken ct = default)
    {
        var merged = await _db.Sessions.IgnoreQueryFilters()
            .Where(s => s.TenantId == tenantId && s.MergedAtUtc != null && (since == null || s.MergedAtUtc >= since))
            .Select(s => new { s.FixRounds, s.CreatedAtUtc, s.MergedAtUtc })
            .ToListAsync(ct).ConfigureAwait(false);
        var stuck = await _db.Sessions.IgnoreQueryFilters()
            .CountAsync(s => s.TenantId == tenantId && (s.Status == "Failed" || s.Status == "Blocked"), ct).ConfigureAwait(false);
        return DeliverySummary.From(merged.Select(m => (m.FixRounds, (m.MergedAtUtc!.Value - m.CreatedAtUtc).TotalHours)).ToList(), stuck);
    }

    public async Task<IReadOnlyList<TaskOutcome>> ListOutcomesForTenantAsync(string tenantId, DateTimeOffset? since = null, CancellationToken ct = default)
    {
        var tasks = _db.Sessions.IgnoreQueryFilters().AsNoTracking().Where(s => s.TenantId == tenantId);
        var merged = tasks.Where(s => s.MergedAtUtc != null);
        var stuck = tasks.Where(s => s.MergedAtUtc == null && (s.Status == "Failed" || s.Status == "Blocked"));
        if (since is { } cutoff)
        {
            merged = merged.Where(s => s.MergedAtUtc >= cutoff);
            // A stuck task belongs to the period it got stuck in; a failed one has no such date, so its start.
            stuck = stuck.Where(s => (s.BlockedAtUtc ?? s.CreatedAtUtc) >= cutoff);
        }
        var outcomes = await merged.Select(s => new TaskOutcome(s.Id, s.FixRounds, true)).ToListAsync(ct).ConfigureAwait(false);
        outcomes.AddRange(await stuck.Select(s => new TaskOutcome(s.Id, s.FixRounds, false)).ToListAsync(ct).ConfigureAwait(false));
        return outcomes;
    }

    public async Task<bool> RecomputeSessionStatusForTenantAsync(string tenantId, Guid sessionId, CancellationToken ct = default)
    {
        var session = await _db.Sessions
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.TenantId == tenantId, ct)
            .ConfigureAwait(false);
        if (session is null)
        {
            return false;
        }

        var repos = await _db.SessionRepos
            .IgnoreQueryFilters()
            .Where(r => r.TenantId == tenantId && r.SessionId == sessionId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (repos.Count == 0)
        {
            return false;
        }

        var previous = session.Status;
        session.Status = repos.Any(r => r.Status == "Failed") ? "Failed"
            : repos.Any(r => r.Status == "Blocked") ? "Blocked"   // QA gate refused the PR (plan 0.5)
            // A pushed change waits for an approver before its pull request is opened (E1.5): nothing runs, nothing failed.
            : repos.Any(r => r.Status == "AwaitingApproval") ? "Waiting"
            : repos.All(r => r.Status == "Merged") ? "Merged"               // every proposed change is in
            // Done = every repo has a proposed change, tested or not (Accepted / Rejected by the Testing agent).
            // (or reviewed: Reviewed / ChangesRequested by the Reviewer agent).
            : repos.All(r => r.Status is "Done" or "Merged" or "Accepted" or "Rejected" or "Reviewed" or "ChangesRequested") ? "Done"
            : "Running";
        if (session.Status == "Merged") { session.MergedAtUtc ??= DateTimeOffset.UtcNow; }
        StampBlocked(session, previous);

        // Mirror the first PR + first error onto the parent for back-compat display.
        session.PrUrl = repos.FirstOrDefault(r => !string.IsNullOrEmpty(r.PrUrl))?.PrUrl;
        session.Error = repos.FirstOrDefault(r => !string.IsNullOrEmpty(r.Error))?.Error;

        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }
}
