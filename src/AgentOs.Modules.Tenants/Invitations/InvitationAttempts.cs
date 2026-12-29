// What anonymous use of one invitation link may cost (#337). The link's holder is anonymous, and neither a request limiter
// nor a sign-in stands between them and the accept (on the sign-up page it runs inside an open circuit), so two things are
// bounded here, per invitation:
//   • guessing the invited address: after MaxWrongAddresses in a Window every address is refused, the right one too, so the
//     answer tells a guesser nothing;
//   • the audit trail, which nobody can delete from: one row per reason and Window, the next one says how many it stands for.
// In memory, per process, like the API tokens' throttle. Only invitations that exist get in, and idle ones are dropped.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace AgentOs.Modules.Tenants.Invitations;

internal sealed class InvitationAttempts
{
    /// <summary>Wrong addresses tolerated per invitation and <see cref="Window"/>.</summary>
    public const int MaxWrongAddresses = 10;

    /// <summary>How long wrong addresses count and one audit row stands for its reason.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private const int PruneAbove = 1_000;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Tally> _byInvitation = [];

    /// <summary>The process-wide instance.</summary>
    public static InvitationAttempts Shared { get; } = new();

    /// <summary><see cref="InvitationRules.CheckAcceptance"/>, with the wrong addresses counted.</summary>
    public InvitationAcceptance Check(InvitationRecord invitation, string? presentedEmail, DateTimeOffset now)
    {
        var outcome = InvitationRules.CheckAcceptance(invitation.StatusAt(now), invitation.EmailNormalized, presentedEmail);
        if (outcome is not (InvitationAcceptance.Ok or InvitationAcceptance.EmailMismatch)) { return outcome; }
        lock (_gate)
        {
            // The usual accept leaves nothing behind.
            if (outcome == InvitationAcceptance.Ok && !_byInvitation.ContainsKey(invitation.Id)) { return outcome; }
            var tally = TallyOf(invitation.Id, now);
            if (now - tally.CountingSince >= Window)
            {
                tally.CountingSince = now;
                tally.WrongAddresses = 0;
            }
            if (tally.WrongAddresses >= MaxWrongAddresses) { return InvitationAcceptance.TooManyTries; }
            if (outcome == InvitationAcceptance.EmailMismatch) { tally.WrongAddresses++; }
            return outcome;
        }
    }

    /// <summary>Whether this refusal gets an audit row, and how many earlier ones that got none it stands for.</summary>
    public bool ShouldAudit(Guid invitationId, string reason, DateTimeOffset now, out int unrecorded)
    {
        lock (_gate)
        {
            var tally = TallyOf(invitationId, now);
            if (tally.Audited.TryGetValue(reason, out var last) && now - last.At < Window)
            {
                tally.Audited[reason] = last with { Unrecorded = last.Unrecorded + 1 };
                unrecorded = 0;
                return false;
            }
            unrecorded = last.Unrecorded;
            tally.Audited[reason] = (now, 0);
            return true;
        }
    }

    private Tally TallyOf(Guid invitationId, DateTimeOffset now)
    {
        if (!_byInvitation.TryGetValue(invitationId, out var tally))
        {
            if (_byInvitation.Count >= PruneAbove)
            {
                foreach (var idle in _byInvitation.Where(t => now - t.Value.LastSeen >= Window).Select(t => t.Key).ToList())
                {
                    _byInvitation.Remove(idle);
                }
            }
            _byInvitation[invitationId] = tally = new Tally { CountingSince = now };
        }
        tally.LastSeen = now;
        return tally;
    }

    private sealed class Tally
    {
        public DateTimeOffset LastSeen { get; set; }

        public DateTimeOffset CountingSince { get; set; }

        public int WrongAddresses { get; set; }

        public Dictionary<string, (DateTimeOffset At, int Unrecorded)> Audited { get; } = new(StringComparer.Ordinal);
    }
}
