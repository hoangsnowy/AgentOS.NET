// #337 — what anonymous use of one invitation link may cost: ten wrong addresses an hour, then every address is refused (the
// right one too, so the answer tells a guesser nothing), and one audit row per reason and hour that says how many it stands for.

using System;
using System.Linq;
using System.Threading.Tasks;
using AgentOs.Modules.Tenants.Invitations;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Tenants;

public sealed class InvitationAttemptsTests
{
    private const string Right = "bob@acme.test";
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 1, 0, 0, TimeSpan.Zero);

    private readonly InvitationAttempts _attempts = new();
    private readonly InvitationRecord _invitation = Invitation();

    [Fact]
    public void Check_AfterTenWrongAddresses_RefusesEvenTheRightOne_UntilTheHourIsOver()
    {
        for (var i = 0; i < InvitationAttempts.MaxWrongAddresses; i++)
        {
            _attempts.Check(_invitation, $"guess{i}@acme.test", Now).ShouldBe(InvitationAcceptance.EmailMismatch);
        }

        _attempts.Check(_invitation, "guess@acme.test", Now.AddMinutes(1)).ShouldBe(InvitationAcceptance.TooManyTries);
        _attempts.Check(_invitation, Right, Now.AddMinutes(59)).ShouldBe(InvitationAcceptance.TooManyTries);
        _attempts.Check(Invitation(), Right, Now).ShouldBe(InvitationAcceptance.Ok);          // another invitation is untouched
        _attempts.Check(_invitation, Right, Now.AddHours(1)).ShouldBe(InvitationAcceptance.Ok);
    }

    // A typo or two costs nothing, and an empty field is not a guess.
    [Fact]
    public void Check_AFewTypos_TheRightAddressStillWorks()
    {
        for (var i = 0; i < 30; i++) { _attempts.Check(_invitation, " ", Now).ShouldBe(InvitationAcceptance.EmailRequired); }
        for (var i = 1; i < InvitationAttempts.MaxWrongAddresses; i++) { _attempts.Check(_invitation, "bod@acme.test", Now).ShouldBe(InvitationAcceptance.EmailMismatch); }

        _attempts.Check(_invitation, " BOB@Acme.test ", Now).ShouldBe(InvitationAcceptance.Ok);
    }

    [Fact]
    public void Check_ConcurrentGuesses_NeverMoreThanTenAreCompared()
    {
        var outcomes = new InvitationAcceptance[200];
        Parallel.For(0, outcomes.Length, i => outcomes[i] = _attempts.Check(_invitation, $"guess{i}@acme.test", Now));

        outcomes.Count(o => o == InvitationAcceptance.EmailMismatch).ShouldBe(InvitationAttempts.MaxWrongAddresses);
        outcomes.Count(o => o == InvitationAcceptance.TooManyTries).ShouldBe(200 - InvitationAttempts.MaxWrongAddresses);
    }

    // The state comes first, as in the rules: a used invitation says "used" whoever asks, and that is no guess.
    [Fact]
    public void Check_UsedInvitation_SaysSo_AndCountsNothing()
    {
        var used = _invitation with { AcceptedAtUtc = Now };
        for (var i = 0; i < 30; i++) { _attempts.Check(used, "eve@evil.test", Now).ShouldBe(InvitationAcceptance.AlreadyUsed); }

        _attempts.Check(_invitation, Right, Now).ShouldBe(InvitationAcceptance.Ok);
    }

    [Fact]
    public void ShouldAudit_OneRowPerReasonAndHour_TheNextSaysHowManyItStandsFor()
    {
        _attempts.ShouldAudit(_invitation.Id, "AlreadyUsed", Now, out var before).ShouldBeTrue();
        before.ShouldBe(0);
        for (var i = 1; i <= 49; i++) { _attempts.ShouldAudit(_invitation.Id, "AlreadyUsed", Now.AddMinutes(i), out _).ShouldBeFalse(); }
        _attempts.ShouldAudit(_invitation.Id, "EmailMismatch", Now, out _).ShouldBeTrue();    // another reason has its own row
        _attempts.ShouldAudit(Guid.NewGuid(), "AlreadyUsed", Now, out _).ShouldBeTrue();      // and so has another invitation

        _attempts.ShouldAudit(_invitation.Id, "AlreadyUsed", Now.AddHours(1), out before).ShouldBeTrue();
        before.ShouldBe(49);
        _attempts.ShouldAudit(_invitation.Id, "AlreadyUsed", Now.AddHours(2), out before).ShouldBeTrue();
        before.ShouldBe(0);
    }

    // Idle invitations are dropped, busy ones are not: a flood over many links can't reset the count of one.
    [Fact]
    public void Check_ManyInvitations_DropsOnlyTheIdleOnes()
    {
        for (var i = 0; i < InvitationAttempts.MaxWrongAddresses; i++) { _attempts.Check(_invitation, "eve@evil.test", Now); }

        for (var i = 0; i < 3_000; i++) { _attempts.Check(Invitation(), "eve@evil.test", Now.AddMinutes(30)); }

        _attempts.Check(_invitation, Right, Now.AddMinutes(31)).ShouldBe(InvitationAcceptance.TooManyTries);
    }

    private static InvitationRecord Invitation()
        => new(Guid.NewGuid(), "acme", "Bob@acme.test", Right, "member", "admin-1", Now.AddHours(-1), Now.AddDays(3));
}
