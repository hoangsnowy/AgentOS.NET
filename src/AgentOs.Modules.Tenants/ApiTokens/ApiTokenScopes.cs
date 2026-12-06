// E1.3 — what an API token may do, and whom it acts as.
//   Scopes  read  — safe HTTP methods (GET/HEAD/OPTIONS): runs, results, settings views
//           run   — also unsafe methods (POST/PUT/PATCH/DELETE): start runs, write data; MCP (JSON-RPC over POST)
//           admin — also the tenant-admin policy (the token's principal gets the admin role)
//   Scopes are closed upwards (admin ⇒ run ⇒ read), so a token holds one of three levels. The level is enforced by
//   ApiTokenScopeMiddleware (method → scope) and by the role claim (admin endpoints need role admin).
//   Kinds   personal — acts as the member who created it (sub = their user id); revoked when they are removed
//           service  — a tenant service account (sub = apitoken:<id>); admins only

using System;
using System.Collections.Generic;
using System.Linq;
using AgentOs.SharedKernel.Identity;

namespace AgentOs.Modules.Tenants.ApiTokens;

/// <summary>API token scopes (E1.3).</summary>
public static class ApiTokenScopes
{
    /// <summary>Read-only: safe HTTP methods.</summary>
    public const string Read = "read";

    /// <summary>Read + start runs / write (unsafe HTTP methods).</summary>
    public const string Run = "run";

    /// <summary>Run + the tenant-admin role.</summary>
    public const string Admin = "admin";

    /// <summary>The claim carrying the space-separated scopes (OAuth 2.0 convention).</summary>
    public const string ClaimType = "scope";

    /// <summary>Every scope, lowest first.</summary>
    public static IReadOnlyList<string> All { get; } = [Read, Run, Admin];

    /// <summary>The closed set for a requested level or list: admin ⇒ run ⇒ read. Throws on an unknown scope or none.</summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string>? requested)
    {
        var highest = -1;
        var scopes = (requested ?? []).Select(raw => raw?.Trim().ToLowerInvariant() ?? string.Empty).Where(s => s.Length > 0);
        foreach (var scope in scopes)
        {
            var rank = Rank(scope);
            if (rank < 0)
            {
                throw new InvalidOperationException($"Unknown scope '{scope}'. Scopes: {string.Join(", ", All)}.");
            }
            highest = Math.Max(highest, rank);
        }
        if (highest < 0)
        {
            throw new InvalidOperationException($"Choose at least one scope: {string.Join(", ", All)}.");
        }
        return All.Take(highest + 1).ToArray();
    }

    /// <summary>Space-separated storage / claim form.</summary>
    public static string Format(IEnumerable<string> scopes) => string.Join(' ', scopes);

    /// <summary>Parse the storage / claim form (unknown entries dropped).</summary>
    public static IReadOnlyList<string> Parse(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(s => Rank(s) >= 0).ToArray();

    /// <summary>True when <paramref name="granted"/> (space-separated) includes <paramref name="scope"/>.</summary>
    public static bool Allows(string? granted, string scope) => Parse(granted).Contains(scope, StringComparer.Ordinal);

    /// <summary>The role a token with <paramref name="scopes"/> carries.</summary>
    public static string RoleFor(IEnumerable<string> scopes) => scopes.Contains(Admin, StringComparer.Ordinal) ? "admin" : "member";

    /// <summary>
    /// The role a NEW token stores and its principal carries (RBAC v2 × E1.3). A service account gets the scope-derived
    /// role (<see cref="RoleFor"/>: admin scope ⇒ admin, else the legacy member alias). A personal token acts as its owner
    /// and never carries more than the owner holds: one of the owner's RBAC roles (<see cref="PersonalPreference"/>), with
    /// <c>admin</c> only under the admin scope — an admin's run/read token falls back to the legacy member alias, a
    /// subset of admin. An owner with no known role gets <c>viewer</c>. The HTTP method is still gated by the scope
    /// (<see cref="ApiTokenScopeMiddleware"/>), so the two compose: a token may do what its role permits AND its scope allows.
    /// </summary>
    /// <param name="kind">Personal or service.</param>
    /// <param name="scopes">The normalized scopes.</param>
    /// <param name="ownerRoles">The creator's realm roles; null = a pre-RBAC caller (admin when <paramref name="isAdmin"/>, else member).</param>
    /// <param name="isAdmin">The creator holds ManageApiTokens.</param>
    public static string RoleForToken(string kind, IReadOnlyCollection<string> scopes, IReadOnlyCollection<string>? ownerRoles, bool isAdmin)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var scoped = RoleFor(scopes);
        if (!string.Equals(kind, ApiTokenKind.Personal, StringComparison.Ordinal)) { return scoped; }
        var roles = ownerRoles ?? (isAdmin ? [UserRoles.Admin] : [UserRoles.LegacyMember]);
        var adminScope = scopes.Contains(Admin, StringComparer.Ordinal);
        if (roles.Contains(UserRoles.Admin, StringComparer.Ordinal))
        {
            return adminScope ? UserRoles.Admin : UserRoles.LegacyMember;
        }
        // Not an admin: the admin scope is refused at creation, so only the owner's own roles remain to pick from.
        return PersonalPreference.FirstOrDefault(r => roles.Contains(r, StringComparer.Ordinal)) ?? UserRoles.Viewer;
    }

    // A token carries one role: the first the owner holds, the one doing the most work first (run agents before deciding
    // gates before reading the audit trail). Every entry's permissions are a subset of the owner's.
    private static readonly string[] PersonalPreference =
        [UserRoles.LegacyMember, UserRoles.Developer, UserRoles.Approver, UserRoles.Auditor, UserRoles.Viewer];

    /// <summary>Scopes for a legacy row that only had a role.</summary>
    public static string FromLegacyRole(string? role) => Format(string.Equals(role, "admin", StringComparison.Ordinal) ? All : [Read, Run]);

    /// <summary>The highest scope of the set (for display).</summary>
    public static string Highest(IEnumerable<string> scopes) => scopes.OrderBy(Rank).LastOrDefault() ?? Read;

    private static int Rank(string scope) => scope switch
    {
        Read => 0,
        Run => 1,
        Admin => 2,
        _ => -1,
    };
}

/// <summary>Why a member's personal tokens were revoked together (the audit row's detail).</summary>
public static class ApiTokenRevokeReasons
{
    /// <summary>The member was removed from the workspace.</summary>
    public const string OwnerRemoved = "owner removed";

    /// <summary>The member's roles changed — a personal token keeps the role it was created with, so it goes.</summary>
    public const string OwnerRolesChanged = "owner roles changed";
}

/// <summary>API token kinds (E1.3).</summary>
public static class ApiTokenKind
{
    /// <summary>Acts as the member who created it.</summary>
    public const string Personal = "personal";

    /// <summary>A tenant service account (admins only).</summary>
    public const string Service = "service";

    /// <summary>True for a known kind.</summary>
    public static bool IsKnown(string? kind) => kind is Personal or Service;
}
