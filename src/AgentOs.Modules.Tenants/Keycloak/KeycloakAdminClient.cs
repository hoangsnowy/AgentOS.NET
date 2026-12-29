// Typed HttpClient over the Keycloak Admin REST API. Caches the admin token (master-realm password grant, or a
// service-account client_credentials token from the app realm) for the
// majority of its lifetime so back-to-back provisioning calls don't re-login on every hop.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.SharedKernel.Http;
using AgentOs.SharedKernel.Identity;
using AgentOs.SharedKernel.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Timeout;

namespace AgentOs.Modules.Tenants.Keycloak;

/// <summary>Typed HttpClient over the Keycloak Admin REST API. Base address is the realm root.</summary>
public sealed class KeycloakAdminClient : IKeycloakAdminClient, IDisposable
{
    private readonly HttpClient _http;
    private readonly KeycloakAdminOptions _options;
    private readonly ILogger<KeycloakAdminClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _cachedToken;
    private DateTimeOffset _cachedTokenExpiresAt;

    // A random value on every account this client makes: how a call whose answer got lost knows its own account again.
    private const string CreationMark = "agentos_creation";

    /// <summary>How long to wait before the second look for an account whose creation Keycloak did not confirm.</summary>
    internal TimeSpan SecondLook { get; init; } = TimeSpan.FromSeconds(3);

    public KeycloakAdminClient(HttpClient http, IOptions<KeycloakAdminOptions> options, ILogger<KeycloakAdminClient> logger)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        _http = http;
        _options = options.Value;
        _logger = logger;
        if (_http.BaseAddress is null && !string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            _http.BaseAddress = new Uri(_options.BaseUrl.TrimEnd('/') + "/");
        }
    }

    /// <inheritdoc />
    public async Task<string> CreateUserAsync(
        string username,
        string email,
        string tenantId,
        IReadOnlyList<string> realmRoles,
        bool sendVerifyEmail,
        string? password = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(realmRoles);

        var token = await GetAdminTokenAsync(ct).ConfigureAwait(false);

        // Keycloak's default user-profile config requires firstName + lastName for a "fully set up"
        // account — without them the token endpoint rejects login with "Account is not fully set up".
        // We don't ask for them on the sign-up form so fall back to the username for both.
        // emailVerified:false whenever we're about to send a verify-email action (realm-level
        // verifyEmail then blocks login until the link is clicked). When no email goes out — admin
        // invite without sendVerifyEmail, or self-signup with no email — leave it true so the user
        // can log in immediately.
        var emailVerified = !sendVerifyEmail;
        var mark = Guid.NewGuid().ToString("N");
        var attributes = new Dictionary<string, string[]> { ["tenant"] = [tenantId], [CreationMark] = [mark] };
        object createBody = string.IsNullOrEmpty(password)
            ? new
            {
                username,
                email,
                firstName = username,
                lastName = username,
                enabled = true,
                emailVerified,
                attributes,
            }
            : new
            {
                username,
                email,
                firstName = username,
                lastName = username,
                enabled = true,
                emailVerified,
                attributes,
                credentials = new[]
                {
                    new { type = "password", value = password, temporary = false },
                },
            };
        // Sent once: a retry of a creation that had worked would be answered with 409 "user exists".
        using var create = BuildRequest(HttpMethod.Post, $"admin/realms/{_options.Realm}/users", token, createBody).SendOnce();
        var userId = await SendCreateAsync(create, username, mark, token, ct).ConfigureAwait(false);

        // The account exists from here on. Whatever fails next (a role grant, a cancelled request, a dropped
        // connection) must not leave it behind: callers take "CreateUserAsync threw" as "no account was created" and
        // e.g. hand an invitation back (GAP-11). Delete it before rethrowing; if even that fails, say so with a typed
        // exception so the caller can keep its own state consumed instead of offering a second account.
        try
        {
            await FinishUserAsync(userId, realmRoles, sendVerifyEmail, password, token, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!await TryDeleteLeftBehindUserAsync(userId, ex).ConfigureAwait(false))
            {
                throw KeycloakUserLeftBehindException.For(userId, ex);
            }
            throw;
        }

        return userId;
    }

    // The new account's id. Callers take an ordinary exception as "there is no account", so one is thrown only when that is
    // certain: Keycloak refused, or the request never reached it. When the answer got lost, the account is looked up by the
    // mark this very call gave it: the same person may be trying a second time, and that other call's account is not ours to
    // go on with, or to delete.
    private async Task<string> SendCreateAsync(HttpRequestMessage create, string username, string mark, string token, CancellationToken ct)
    {
        Exception lost;
        var mayStillCome = true;
        try
        {
            using var resp = await _http.SendAsync(create, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode && resp.Headers.Location is { } location)
            {
                return location.ToString().TrimEnd('/').Split('/').Last();
            }
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var refused = KeycloakAdminException.Refused("create-user", resp.StatusCode, body);
            // "Created" without an address is no refusal, and an error of a gateway says little about Keycloak behind it.
            if ((int)resp.StatusCode is >= 400 and < 500 && resp.StatusCode != HttpStatusCode.RequestTimeout) { throw refused; }
            // After these, "there is none" can be believed: Keycloak failed, or was not there. The others gave up waiting for it.
            mayStillCome = resp.StatusCode is not (HttpStatusCode.InternalServerError or HttpStatusCode.ServiceUnavailable);
            lost = refused;
        }
        catch (Exception ex) when (MayHaveArrived(ex))
        {
            lost = ex;
        }

        for (var look = 0; look < 2; look++)
        {
            if (look > 0) { await Task.Delay(SecondLook, CancellationToken.None).ConfigureAwait(false); }
            var (answered, userId) = await FindMarkedAsync(username, mark, token).ConfigureAwait(false);
            if (userId is not null)
            {
                _logger.LogWarning(lost, "Keycloak did not confirm user {UserId}, but the account is there; going on with it.", LogSafe.Scrub(userId));
                return userId;
            }
            if (answered && !mayStillCome) { throw lost; }
        }
        throw KeycloakUserLeftBehindException.Unknown(username, lost);
    }

    // An open circuit or a refused connection never got to Keycloak. A timeout or a connection that broke may have.
    private static bool MayHaveArrived(Exception ex) => ex switch
    {
        TimeoutRejectedException or OperationCanceledException => true,
        HttpRequestException http => http.HttpRequestError is not (HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
            or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError),
        _ => false,
    };

    // The account that carries this call's mark; whether Keycloak answered at all. A realm that doesn't keep the mark (its user
    // profile drops attributes it doesn't know) shows none: then nobody knows, which is safe.
    private async Task<(bool Answered, string? UserId)> FindMarkedAsync(string username, string mark, string token)
    {
        try
        {
            using var req = BuildRequest(HttpMethod.Get,
                $"admin/realms/{_options.Realm}/users?username={Uri.EscapeDataString(username)}&exact=true&briefRepresentation=false", token);
            using var resp = await _http.SendAsync(req, CancellationToken.None).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) { return (false, null); }
            var users = await resp.Content.ReadFromJsonAsync<List<UserDto>>(CancellationToken.None).ConfigureAwait(false) ?? [];
            var ours = users.Find(u => u.Attributes is { } attributes && attributes.TryGetValue(CreationMark, out var marks) && marks.Contains(mark));
            // An account of that name without our mark leaves it open: another call's, or ours in a realm that keeps no marks.
            return (users.Count == 0, ours?.Id);
        }
        catch (Exception ex) when (IsFailedCall(ex))
        {
            _logger.LogWarning(ex, "Looking for an account that Keycloak did not confirm failed.");
            return (false, null);
        }
    }

    // HttpClient reports its own timeout as a TaskCanceledException even with CancellationToken.None; the resilience handler
    // (ServiceDefaults) throws its own kinds for a timeout and an open circuit.
    internal static bool IsFailedCall(Exception ex)
        => ex is HttpRequestException or InvalidOperationException or TimeoutException or OperationCanceledException or JsonException
            or ExecutionRejectedException;

    // Role grants + the actions email for a user that already exists. Split out so CreateUserAsync can compensate.
    private async Task FinishUserAsync(
        string userId, IReadOnlyList<string> realmRoles, bool sendVerifyEmail, string? password, string token, CancellationToken ct)
    {
        if (realmRoles.Count > 0)
        {
            var roleMappings = new List<object>(realmRoles.Count);
            foreach (var roleName in realmRoles)
            {
                var roleJson = await ResolveRoleAsync(roleName, token, ct).ConfigureAwait(false);
                if (roleJson is null)
                {
                    continue;
                }
                roleMappings.Add(new { id = roleJson.Id, name = roleJson.Name });
            }

            if (roleMappings.Count > 0)
            {
                using var grant = BuildRequest(HttpMethod.Post,
                    $"admin/realms/{_options.Realm}/users/{userId}/role-mappings/realm", token, roleMappings);
                using var grantResp = await _http.SendAsync(grant, ct).ConfigureAwait(false);
                if (!grantResp.IsSuccessStatusCode)
                {
                    var body = await grantResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    throw KeycloakAdminException.Refused("grant-roles", grantResp.StatusCode, body);
                }
            }
        }

        if (sendVerifyEmail)
        {
            // Self-signup users (password supplied) already chose a password → skip UPDATE_PASSWORD;
            // admin-invited users (no password) need both: pick a password and verify the email.
            var actionList = string.IsNullOrEmpty(password) ? InviteActions : VerifyOnlyActions;
            using var actions = BuildRequest(HttpMethod.Put,
                $"admin/realms/{_options.Realm}/users/{userId}/execute-actions-email", token,
                actionList);
            using var actionsResp = await _http.SendAsync(actions, ct).ConfigureAwait(false);
            if (!actionsResp.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Keycloak execute-actions-email failed for {UserId}: {Status} — user created but no invite email sent",
                    userId, actionsResp.StatusCode);
            }
        }
    }

    // Compensating delete for a half-created user. Runs under CancellationToken.None: the caller's request may be the
    // very thing that was cancelled. Returns false (and logs) when the account is still there.
    private async Task<bool> TryDeleteLeftBehindUserAsync(string userId, Exception cause)
    {
        try
        {
            await DeleteUserAsync(userId, CancellationToken.None).ConfigureAwait(false);
            _logger.LogWarning(cause, "Keycloak user {UserId} was removed again because its set-up failed.", LogSafe.Scrub(userId));
            return true;
        }
        catch (Exception deleteEx) when (IsFailedCall(deleteEx))
        {
            _logger.LogError(deleteEx,
                "Keycloak user {UserId} was created, its set-up failed, and removing it failed too — the account is left behind.",
                LogSafe.Scrub(userId));
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<KeycloakUser>> ListUsersByTenantAsync(string tenantId, int max = 200, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var token = await GetAdminTokenAsync(ct).ConfigureAwait(false);
        // Keycloak supports `q=tenant:<value>` since v15, but its semantics changed between minor
        // releases — fetch + client-side filter keeps this portable for the dev realms we target.
        using var listReq = BuildRequest(HttpMethod.Get,
            $"admin/realms/{_options.Realm}/users?max={max}&briefRepresentation=false", token);
        using var listResp = await _http.SendAsync(listReq, ct).ConfigureAwait(false);
        if (!listResp.IsSuccessStatusCode)
        {
            var body = await listResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw KeycloakAdminException.Refused("list-users", listResp.StatusCode, body);
        }
        var dtos = await listResp.Content.ReadFromJsonAsync<List<UserDto>>(ct).ConfigureAwait(false)
            ?? new List<UserDto>();
        var matched = new List<KeycloakUser>(dtos.Count);
        foreach (var dto in dtos)
        {
            if (dto.Attributes is null) { continue; }
            if (!dto.Attributes.TryGetValue("tenant", out var values) || values is null) { continue; }
            if (!values.Contains(tenantId, StringComparer.Ordinal)) { continue; }
            var roles = await FetchRealmRolesAsync(dto.Id, token, ct).ConfigureAwait(false);
            matched.Add(new KeycloakUser(dto.Id, dto.Username, dto.Email, dto.Enabled, dto.EmailVerified, roles));
        }
        return matched;
    }

    private async Task<IReadOnlyList<string>> FetchRealmRolesAsync(string userId, string token, CancellationToken ct)
    {
        using var req = BuildRequest(HttpMethod.Get, $"admin/realms/{_options.Realm}/users/{userId}/role-mappings/realm", token);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) { return Array.Empty<string>(); }
        var dtos = await resp.Content.ReadFromJsonAsync<List<KeycloakRoleDto>>(ct).ConfigureAwait(false);
        if (dtos is null) { return Array.Empty<string>(); }
        return dtos
            .Where(d => !string.IsNullOrEmpty(d.Name))
            .Select(d => d.Name!)
            .ToList();
    }

    /// <inheritdoc />
    public async Task DeleteUserAsync(string userId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var token = await GetAdminTokenAsync(ct).ConfigureAwait(false);
        using var req = BuildRequest(HttpMethod.Delete, $"admin/realms/{_options.Realm}/users/{userId}", token);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw KeycloakAdminException.Refused("delete-user", resp.StatusCode, body);
        }
    }

    /// <inheritdoc />
    public async Task UpdateUserRolesAsync(string userId, IReadOnlyList<string> roles, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(roles);

        var desired = roles
            .Where(r => ManagedRoles.Contains(r, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var token = await GetAdminTokenAsync(ct).ConfigureAwait(false);

        // Current realm role mappings for the user.
        using var curReq = BuildRequest(HttpMethod.Get, $"admin/realms/{_options.Realm}/users/{userId}/role-mappings/realm", token);
        using var curResp = await _http.SendAsync(curReq, ct).ConfigureAwait(false);
        if (!curResp.IsSuccessStatusCode)
        {
            var body = await curResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw KeycloakAdminException.Refused("get-role-mappings", curResp.StatusCode, body);
        }
        var current = await curResp.Content.ReadFromJsonAsync<List<KeycloakRoleDto>>(ct).ConfigureAwait(false)
            ?? new List<KeycloakRoleDto>();
        var currentManaged = current.Where(r => ManagedRoles.Contains(r.Name, StringComparer.Ordinal)).ToList();

        // Revoke managed roles no longer desired.
        var toRemove = currentManaged.Where(r => !desired.Contains(r.Name, StringComparer.Ordinal)).ToList();
        if (toRemove.Count > 0)
        {
            using var del = BuildRequest(HttpMethod.Delete,
                $"admin/realms/{_options.Realm}/users/{userId}/role-mappings/realm", token,
                toRemove.Select(r => new { id = r.Id, name = r.Name }).ToList());
            using var delResp = await _http.SendAsync(del, ct).ConfigureAwait(false);
            if (!delResp.IsSuccessStatusCode)
            {
                var body = await delResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw KeycloakAdminException.Refused("revoke-roles", delResp.StatusCode, body);
            }
        }

        // Grant desired roles not already present — resolve each role's id first.
        var currentNames = current.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var toAdd = new List<object>();
        foreach (var roleName in desired.Where(d => !currentNames.Contains(d)))
        {
            var dto = await ResolveRoleAsync(roleName, token, ct).ConfigureAwait(false);
            if (dto is not null) { toAdd.Add(new { id = dto.Id, name = dto.Name }); }
        }
        if (toAdd.Count > 0)
        {
            using var grant = BuildRequest(HttpMethod.Post,
                $"admin/realms/{_options.Realm}/users/{userId}/role-mappings/realm", token, toAdd);
            using var grantResp = await _http.SendAsync(grant, ct).ConfigureAwait(false);
            if (!grantResp.IsSuccessStatusCode)
            {
                var body = await grantResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw KeycloakAdminException.Refused("grant-roles", grantResp.StatusCode, body);
            }
        }
    }

    // A realm imported before RBAC v2 (E1.2) lacks viewer/developer/approver/auditor — an existing realm is never
    // re-imported. Assigning one of OUR managed roles therefore creates it on first use (idempotent: 409 = a concurrent
    // create won), so a lab / prod realm self-heals without a manual step. Any other missing role is only logged.
    private async Task<KeycloakRoleDto?> ResolveRoleAsync(string roleName, string token, CancellationToken ct)
    {
        var path = $"admin/realms/{_options.Realm}/roles/{Uri.EscapeDataString(roleName)}";
        using (var roleReq = BuildRequest(HttpMethod.Get, path, token))
        using (var roleResp = await _http.SendAsync(roleReq, ct).ConfigureAwait(false))
        {
            if (roleResp.IsSuccessStatusCode)
            {
                return await roleResp.Content.ReadFromJsonAsync<KeycloakRoleDto>(ct).ConfigureAwait(false);
            }
            if (roleResp.StatusCode != System.Net.HttpStatusCode.NotFound || !ManagedRoles.Contains(roleName, StringComparer.Ordinal))
            {
                _logger.LogWarning("Keycloak role {Role} lookup failed: {Status}", LogSafe.Scrub(roleName), roleResp.StatusCode);
                return null;
            }
        }

        using (var create = BuildRequest(HttpMethod.Post, $"admin/realms/{_options.Realm}/roles", token,
            new { name = roleName, description = RoleDescription(roleName) }))
        using (var createResp = await _http.SendAsync(create, ct).ConfigureAwait(false))
        {
            if (!createResp.IsSuccessStatusCode && createResp.StatusCode != System.Net.HttpStatusCode.Conflict)
            {
                _logger.LogWarning("Keycloak role {Role} could not be created: {Status}", LogSafe.Scrub(roleName), createResp.StatusCode);
                return null;
            }
        }
        _logger.LogInformation("Keycloak realm role {Role} created (RBAC v2)", LogSafe.Scrub(roleName));

        using var again = BuildRequest(HttpMethod.Get, path, token);
        using var againResp = await _http.SendAsync(again, ct).ConfigureAwait(false);
        return againResp.IsSuccessStatusCode
            ? await againResp.Content.ReadFromJsonAsync<KeycloakRoleDto>(ct).ConfigureAwait(false)
            : null;
    }

    // ASCII only: a non-ASCII description made the Keycloak admin API return 400 (CLAUDE.md).
    internal static string RoleDescription(string role) => role switch
    {
        UserRoles.Viewer => "Read-only access to the tenant's work",
        UserRoles.Developer => "Runs agents and works tickets",
        UserRoles.Approver => "Decides design checks and approvals",
        UserRoles.Auditor => "Read-only audit log and evidence",
        UserRoles.Admin => "Tenant administrator",
        _ => "AgentOS.NET role",
    };

    /// <inheritdoc />
    public async Task SendPasswordResetEmailAsync(string userId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var token = await GetAdminTokenAsync(ct).ConfigureAwait(false);
        using var req = BuildRequest(HttpMethod.Put,
            $"admin/realms/{_options.Realm}/users/{userId}/execute-actions-email", token,
            VerifyOnlyResetActions);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw KeycloakAdminException.Refused("password-reset email", resp.StatusCode, body);
        }
    }

    /// <inheritdoc />
    public async Task<string?> GetServerVersionAsync(CancellationToken ct = default)
    {
        var token = await GetAdminTokenAsync(ct).ConfigureAwait(false);
        using var req = BuildRequest(HttpMethod.Get, "admin/serverinfo", token);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw KeycloakAdminException.Refused("serverinfo", resp.StatusCode);
        }
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
        return doc.RootElement.TryGetProperty("systemInfo", out var info) && info.TryGetProperty("version", out var v)
            ? v.GetString()
            : null;
    }

    /// <inheritdoc />
    public async Task<string?> GetUserTenantAsync(string userId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var token = await GetAdminTokenAsync(ct).ConfigureAwait(false);
        using var req = BuildRequest(HttpMethod.Get, $"admin/realms/{_options.Realm}/users/{userId}", token);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw KeycloakAdminException.Refused("get-user", resp.StatusCode, body);
        }
        var dto = await resp.Content.ReadFromJsonAsync<UserDto>(ct).ConfigureAwait(false);
        if (dto?.Attributes is null)
        {
            return null;
        }
        return dto.Attributes.TryGetValue("tenant", out var values) ? values?.FirstOrDefault() : null;
    }

    private async Task<string> GetAdminTokenAsync(CancellationToken ct)
    {
        // No BaseAddress ⟺ Keycloak unconfigured (the ctor only sets it when Options.BaseUrl is present).
        // Fail with an actionable message instead of letting HttpClient throw the opaque "An invalid request
        // URI was provided. Either the request URI must be an absolute URI or BaseAddress must be set." —
        // every public method funnels through here, so this is the single guard for the whole client.
        if (_http.BaseAddress is null)
        {
            throw new KeycloakAdminException(
                "User management requires Keycloak, which isn't configured in this environment. "
                + "Run the full stack with `dotnet run --project infra/AgentOs.AppHost` (Aspire wires Keycloak); "
                + "the standalone Web has no identity backend.");
        }

        if (_cachedToken is not null && DateTimeOffset.UtcNow < _cachedTokenExpiresAt)
        {
            return _cachedToken;
        }
        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cachedToken is not null && DateTimeOffset.UtcNow < _cachedTokenExpiresAt)
            {
                return _cachedToken;
            }
            // Service account (on-prem/prod): client_credentials against the app realm, so the master-realm
            // bootstrap admin can be retired after setup. Otherwise (Aspire dev): the master-realm password grant.
            var (tokenPath, fields) = _options.UsesClientCredentials
                ? ($"realms/{Uri.EscapeDataString(_options.Realm)}/protocol/openid-connect/token", new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = _options.ClientId,
                    ["client_secret"] = _options.ClientSecret,
                })
                : ("realms/master/protocol/openid-connect/token", new Dictionary<string, string>
                {
                    ["grant_type"] = "password",
                    ["client_id"] = _options.ClientId,
                    ["username"] = _options.Username,
                    ["password"] = _options.Password,
                });
            using var form = new FormUrlEncodedContent(fields);
            using var resp = await _http.PostAsync(tokenPath, form, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw KeycloakAdminException.Refused("admin token request", resp.StatusCode, body);
            }
            var dto = await resp.Content.ReadFromJsonAsync<TokenDto>(ct).ConfigureAwait(false)
                ?? throw new KeycloakAdminException("Keycloak admin token response is empty.");
            _cachedToken = dto.AccessToken;
            _cachedTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, dto.ExpiresIn - 30));
            return _cachedToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static HttpRequestMessage BuildRequest(HttpMethod method, string path, string token, object? body = null)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            req.Content = JsonContent.Create(body, options: SerializerOptions);
        }
        return req;
    }

    public void Dispose() => _tokenLock.Dispose();

    private static readonly string[] InviteActions = new[] { "UPDATE_PASSWORD", "VERIFY_EMAIL" };
    private static readonly string[] VerifyOnlyActions = new[] { "VERIFY_EMAIL" };
    private static readonly string[] VerifyOnlyResetActions = new[] { "UPDATE_PASSWORD" };
    // RBAC v2: the five roles + the legacy `member` alias — setting a user's roles revokes the managed ones not chosen.
    private static readonly IReadOnlyList<string> ManagedRoles = UserRoles.Managed;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record TokenDto(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);

    private sealed record KeycloakRoleDto(string Id, string Name);

    private sealed class UserDto
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("username")] public string Username { get; set; } = string.Empty;
        [JsonPropertyName("email")] public string? Email { get; set; }
        [JsonPropertyName("enabled")] public bool Enabled { get; set; }
        [JsonPropertyName("emailVerified")] public bool EmailVerified { get; set; }
        [JsonPropertyName("attributes")] public Dictionary<string, List<string>>? Attributes { get; set; }
    }
}
