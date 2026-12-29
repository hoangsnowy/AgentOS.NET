// CreateUserAsync is several Keycloak calls (POST /users, then role grants and the actions email). When a step after
// the POST fails, the client deletes the account it just made so that "CreateUserAsync threw" keeps meaning "no account
// exists" — the sign-up saga relies on that to give an invitation back. This exception is what it throws when that
// compensating delete itself failed: the account is still there, and the caller must NOT treat the failure as a clean
// refusal (GAP-11: one invitation ⇔ at most one audited account). It is also thrown when nobody knows: Keycloak's answer to
// the POST got lost and looking for the account settled nothing (#337).

using System;
using AgentOs.SharedKernel.Logging;

namespace AgentOs.Modules.Tenants.Keycloak;

/// <summary>An account is, or may be, in the realm although creating it failed: its set-up failed and removing it failed too
/// (<see cref="UserId"/> names it), or Keycloak never said whether it made the account.</summary>
public sealed class KeycloakUserLeftBehindException : InvalidOperationException
{
    /// <summary>The Keycloak id of the account that still exists; null when nobody knows whether there is one.</summary>
    public string? UserId { get; init; }

    /// <summary>The name of the account that may exist, when <see cref="UserId"/> is not known.</summary>
    public string? Username { get; init; }

    /// <inheritdoc />
    public KeycloakUserLeftBehindException() { }

    /// <inheritdoc />
    public KeycloakUserLeftBehindException(string message) : base(message) { }

    /// <inheritdoc />
    public KeycloakUserLeftBehindException(string message, Exception innerException) : base(message, innerException) { }

    /// <summary>Names the account that could not be removed; <paramref name="cause"/> is the failure that made the
    /// creation abort.</summary>
    public static KeycloakUserLeftBehindException For(string userId, Exception cause) =>
        new($"Keycloak user '{userId}' was created, the remaining set-up failed, and the account could not be removed.", cause)
        {
            UserId = userId,
        };

    /// <summary>Keycloak did not answer the request to create <paramref name="username"/>, and a look at the realm did not settle
    /// it either.</summary>
    public static KeycloakUserLeftBehindException Unknown(string username, Exception cause) =>
        new($"Keycloak did not say whether it created user '{LogSafe.Scrub(username)}'. The account may exist.", cause)
        {
            Username = username,
        };
}
