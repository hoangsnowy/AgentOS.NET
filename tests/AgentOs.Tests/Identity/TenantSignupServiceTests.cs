// Exercises TenantSignupService end-to-end against in-memory fakes. Covers all three modes
// (slug / auto-create / invite), the Keycloak-first saga rollback when the registry write
// throws, and — GAP-11 — invitations as single-use, email-bound, revocable rows: a second use, the wrong address, a
// revoked or an expired invitation is refused (and audited) before any account is created; a failed account creation
// gives the invitation back; a link minted before invitations were rows no longer opens.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentOs.Modules.Tenants;
using AgentOs.Modules.Tenants.Invitations;
using AgentOs.Modules.Tenants.Keycloak;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Identity;

public sealed class TenantSignupServiceTests
{
    private const string ValidPassword = "Sup3rSecure!Pass";
    private static readonly AuditActor Admin = new("admin-1", "10.0.0.1", "tests");

    [Fact]
    public async Task SignupAsync_SlugMode_CreatesTenantAndKeycloakUser()
    {
        var repo = new FakeRepo();
        var kc = Substitute.For<IKeycloakAdminClient>();
        kc.CreateUserAsync(default!, default!, default!, default!, default, default, default)
            .ReturnsForAnyArgs(Task.FromResult("kc-user-1"));
        var svc = NewService(repo, kc);

        var outcome = await svc.SignupAsync(new TenantSignupRequest(
            Username: "alice",
            Password: ValidPassword,
            Email: "alice@example.com",
            TenantId: "acme",
            TenantName: "Acme Corp",
            InviteToken: null));

        outcome.Mode.ShouldBe(SignupMode.Slug);
        outcome.TenantId.ShouldBe("acme");
        outcome.KeycloakUserId.ShouldBe("kc-user-1");
        repo.Records.ShouldContainKey("acme");
        repo.Records["acme"].Name.ShouldBe("Acme Corp");
    }

    [Fact]
    public async Task SignupAsync_AutoCreateMode_GeneratesUniqueSlugFromUsername()
    {
        var repo = new FakeRepo();
        var kc = Substitute.For<IKeycloakAdminClient>();
        kc.CreateUserAsync(default!, default!, default!, default!, default, default, default)
            .ReturnsForAnyArgs(Task.FromResult("kc-user-2"));
        var svc = NewService(repo, kc);

        var outcome = await svc.SignupAsync(new TenantSignupRequest(
            Username: "Alice",
            Password: ValidPassword,
            Email: null,
            TenantId: null,
            TenantName: null,
            InviteToken: null));

        outcome.Mode.ShouldBe(SignupMode.AutoCreate);
        outcome.TenantId.ShouldStartWith("alice-");
        outcome.TenantId.Length.ShouldBeLessThanOrEqualTo(32);
        repo.Records.ShouldContainKey(outcome.TenantId);
    }

    [Fact]
    public async Task SignupAsync_InviteMode_JoinsExistingTenantWithoutCreatingRow()
    {
        var (svc, kc, repo, _, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);

        var outcome = await svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token));

        outcome.Mode.ShouldBe(SignupMode.Invite);
        outcome.TenantId.ShouldBe("acme");
        repo.Records.Count.ShouldBe(1); // no new tenant row
        await kc.Received(1).CreateUserAsync(
            "bob", "bob@acme.test", "acme",
            Arg.Is<IReadOnlyList<string>>(r => r!.Count == 1 && r[0] == "member"),
            true, ValidPassword, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SignupAsync_DbWriteFails_RollsBackKeycloakUser()
    {
        var repo = new ThrowingRepo();
        var kc = Substitute.For<IKeycloakAdminClient>();
        kc.CreateUserAsync(default!, default!, default!, default!, default, default, default)
            .ReturnsForAnyArgs(Task.FromResult("kc-user-x"));
        var svc = NewService(repo, kc);

        await Should.ThrowAsync<InvalidOperationException>(async () => await svc.SignupAsync(new TenantSignupRequest(
            Username: "carol",
            Password: ValidPassword,
            Email: null,
            TenantId: "acme",
            TenantName: null,
            InviteToken: null)));

        await kc.Received(1).DeleteUserAsync("kc-user-x", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SignupAsync_SlugAlreadyExists_RejectsBeforeTouchingKeycloak()
    {
        var repo = new FakeRepo();
        await repo.AddAsync(new TenantRecord("acme", "Acme", DateTimeOffset.UtcNow));
        var kc = Substitute.For<IKeycloakAdminClient>();
        var svc = NewService(repo, kc);

        await Should.ThrowAsync<InvalidOperationException>(async () => await svc.SignupAsync(new TenantSignupRequest(
            Username: "alice", Password: ValidPassword, Email: null,
            TenantId: "acme", TenantName: null, InviteToken: null)));

        await kc.DidNotReceiveWithAnyArgs().CreateUserAsync(default!, default!, default!, default!, default);
    }

    // ── GAP-11: invitations are single-use, bound to an address, revocable, and expire ──

    [Fact]
    public async Task PreviewInvitationAsync_ValidToken_ReturnsThePendingRow()
    {
        var (svc, _, _, _, _) = Invitable();
        var minted = await svc.CreateInvitationAsync("acme", "admin", "Bob@X.test", TimeSpan.FromMinutes(5), Admin);

        var preview = await svc.PreviewInvitationAsync(minted.Token);

        preview.ShouldNotBeNull();
        preview.Id.ShouldBe(minted.Id);
        preview.TenantId.ShouldBe("acme");
        preview.Role.ShouldBe("admin");
        preview.Status.ShouldBe(InvitationStatus.Pending);
        preview.CanAccept.ShouldBeTrue();
    }

    [Fact]
    public async Task PreviewInvitationAsync_TamperedOrMissingToken_ReturnsNull()
    {
        var (svc, _, _, _, _) = Invitable();
        (await svc.PreviewInvitationAsync(null)).ShouldBeNull();
        (await svc.PreviewInvitationAsync("")).ShouldBeNull();
        (await svc.PreviewInvitationAsync("not-a-token")).ShouldBeNull();
    }

    // A link minted before invitations were rows (stateless, reusable, purpose v1) no longer opens: honouring it would
    // keep the old gap open until it expired.
    [Fact]
    public async Task PreviewAndSignup_PreUpgradeStatelessToken_AreRefused()
    {
        var dp = new EphemeralDataProtectionProvider();
        var (svc, kc, _, _, _) = Invitable(dp);
        var legacy = dp.CreateProtector("AgentOs.Modules.Tenants.Invitation.v1").ToTimeLimitedDataProtector().Protect(
            JsonSerializer.Serialize(new LegacyPayload("acme", "admin", null, DateTimeOffset.UtcNow), WebJson),
            TimeSpan.FromHours(1));

        (await svc.PreviewInvitationAsync(legacy)).ShouldBeNull();
        var error = await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("mallory", "m@x.test", legacy)));
        error.Message.ShouldBe(InvitationRules.Describe(InvitationAcceptance.NotFound));
        await kc.DidNotReceiveWithAnyArgs().CreateUserAsync(default!, default!, default!, default!, default);
    }

    // Reuse: the second sign-up with the same link is refused before Keycloak is touched, and the attempt is audited.
    [Fact]
    public async Task SignupAsync_InvitationUsedTwice_SecondIsRefused()
    {
        var (svc, kc, _, audit, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);

        await svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token));
        var error = await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("bob2", "bob@acme.test", invite.Token)));

        error.Message.ShouldBe(InvitationRules.Describe(InvitationAcceptance.AlreadyUsed));
        await kc.Received(1).CreateUserAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        (await svc.PreviewInvitationAsync(invite.Token))!.Status.ShouldBe(InvitationStatus.Accepted);
        audit.Actions.ShouldContain(AuditActions.InvitationAccepted);
        audit.Entries.ShouldContain(e => e.Action == AuditActions.InvitationRefused && e.Target!.Contains("reason=AlreadyUsed", StringComparison.Ordinal));
    }

    // Two people racing with one link: exactly one gets an account (the claim is one conditional write).
    [Fact]
    public async Task SignupAsync_ConcurrentUsesOfOneInvitation_OnlyOneSucceeds()
    {
        var (svc, kc, _, _, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            try
            {
                await svc.SignupAsync(Join($"bob{i}", "bob@acme.test", invite.Token));
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        })));

        attempts.Count(ok => ok).ShouldBe(1);
        await kc.Received(1).CreateUserAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    // Bound to the address: another address (or none) is refused; the invitee can still use it afterwards.
    [Theory]
    [InlineData("eve@evil.test", InvitationAcceptance.EmailMismatch)]
    [InlineData("bob@acme.test.evil", InvitationAcceptance.EmailMismatch)]
    [InlineData(null, InvitationAcceptance.EmailRequired)]
    public async Task SignupAsync_WrongOrMissingEmail_IsRefused_AndTheInvitationStaysUsable(string? email, InvitationAcceptance expected)
    {
        var (svc, kc, _, audit, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("eve", email, invite.Token)));

        error.Message.ShouldBe(InvitationRules.Describe(expected));
        await kc.DidNotReceiveWithAnyArgs().CreateUserAsync(default!, default!, default!, default!, default);
        audit.Entries.ShouldContain(e => e.Action == AuditActions.InvitationRefused && e.TenantId == "acme");
        (await svc.PreviewInvitationAsync(invite.Token))!.Status.ShouldBe(InvitationStatus.Pending);

        // The right person, typing the address in another case and with stray spaces, still gets in.
        (await svc.SignupAsync(Join("bob", "  BOB@Acme.Test ", invite.Token))).Mode.ShouldBe(SignupMode.Invite);
    }

    [Fact]
    public async Task RevokeInvitationAsync_Pending_LinkStopsWorking_AndIsAudited()
    {
        var (svc, kc, _, audit, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);

        (await svc.RevokeInvitationAsync("acme", invite.Id, Admin)).ShouldBeTrue();

        (await svc.PreviewInvitationAsync(invite.Token))!.Status.ShouldBe(InvitationStatus.Revoked);
        var error = await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token)));
        error.Message.ShouldBe(InvitationRules.Describe(InvitationAcceptance.Revoked));
        await kc.DidNotReceiveWithAnyArgs().CreateUserAsync(default!, default!, default!, default!, default);
        audit.Entries.ShouldContain(e => e.Action == AuditActions.InvitationRevoked && e.UserId == "admin-1" && e.IpAddress == "10.0.0.1");
        (await svc.RevokeInvitationAsync("acme", invite.Id, Admin)).ShouldBeFalse();   // already revoked
    }

    [Fact]
    public async Task RevokeInvitationAsync_UsedOrOtherTenant_ReturnsFalse()
    {
        var (svc, _, _, _, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);

        (await svc.RevokeInvitationAsync("other", invite.Id, Admin)).ShouldBeFalse();   // not this tenant's invitation
        await svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token));
        (await svc.RevokeInvitationAsync("acme", invite.Id, Admin)).ShouldBeFalse();    // used: nothing to revoke
        (await svc.ListInvitationsAsync("acme")).Single().Status.ShouldBe(InvitationStatus.Accepted);
    }

    // #337: an administrator revokes while the account is being made. The revoke wins: the account goes again, the link stays
    // dead, and both sides are on the trail.
    [Fact]
    public async Task RevokeInvitationAsync_WhileTheAccountIsBeingMade_Wins_AndTheAccountIsDeleted()
    {
        var (svc, kc, _, audit, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);
        var revoked = false;
        kc.CreateUserAsync(default!, default!, default!, default!, default, default, default).ReturnsForAnyArgs(async _ =>
        {
            revoked = await svc.RevokeInvitationAsync("acme", invite.Id, Admin);
            return "kc-bob";
        });

        var error = await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token)));

        revoked.ShouldBeTrue();
        error.Message.ShouldBe(InvitationRules.Describe(InvitationAcceptance.Revoked));
        await kc.Received(1).DeleteUserAsync("kc-bob", CancellationToken.None);
        (await svc.ListInvitationsAsync("acme")).Single().Status.ShouldBe(InvitationStatus.Revoked);
        audit.Entries.ShouldContain(e => e.Action == AuditActions.InvitationRevoked && e.UserId == "admin-1" && e.Target!.EndsWith(",while_accepting", StringComparison.Ordinal));
        audit.Entries.ShouldContain(e => e.Action == AuditActions.InvitationRefused && e.UserId == "kc-bob" && e.Target!.EndsWith("reason=revoked_while_accepting", StringComparison.Ordinal));
        audit.Actions.ShouldNotContain(AuditActions.InvitationAccepted);
        audit.Actions.ShouldNotContain(AuditActions.SignupCompleted);
    }

    // The bug itself: the account could not be made, and giving the invitation back undid the revoke.
    [Fact]
    public async Task RevokeInvitationAsync_WhileAnAcceptThatFails_IsNotUndoneByTheGiveBack()
    {
        var (svc, kc, _, _, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);
        kc.CreateUserAsync(default!, default!, default!, default!, default, default, default).ReturnsForAnyArgs<Task<string>>(async _ =>
        {
            (await svc.RevokeInvitationAsync("acme", invite.Id, Admin)).ShouldBeTrue();
            throw new InvalidOperationException("Keycloak create-user failed (409): User exists with same username");
        });

        await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("taken", "bob@acme.test", invite.Token)));

        (await svc.PreviewInvitationAsync(invite.Token))!.Status.ShouldBe(InvitationStatus.Revoked);
        var again = await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token)));
        again.Message.ShouldBe(InvitationRules.Describe(InvitationAcceptance.Revoked));
        await kc.DidNotReceiveWithAnyArgs().DeleteUserAsync(default!);
    }

    // Deleting the account failed as well (an HttpClient timeout is an OperationCanceledException): the invitee still hears
    // "withdrawn", and the trail names the account somebody has to remove.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevokeInvitationAsync_WhileAccepting_AccountCannotBeDeleted_TheTrailNamesIt(bool timeout)
    {
        var (svc, kc, _, audit, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);
        kc.CreateUserAsync(default!, default!, default!, default!, default, default, default).ReturnsForAnyArgs(async _ =>
        {
            await svc.RevokeInvitationAsync("acme", invite.Id, Admin);
            return "kc-bob";
        });
        kc.DeleteUserAsync(default!).ThrowsAsyncForAnyArgs(timeout ? new TaskCanceledException("timeout") : new InvalidOperationException("Keycloak is down"));

        var error = await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token)));

        error.Message.ShouldBe(InvitationRules.Describe(InvitationAcceptance.Revoked));
        audit.Entries.ShouldContain(e => e.Action == AuditActions.InvitationRefused && e.UserId == "kc-bob"
            && e.Target!.EndsWith("reason=revoked_while_accepting_account_left", StringComparison.Ordinal));
    }

    // The account was made and could not be recorded. A revoke would not know about it, so it goes again: whatever the
    // administrator did before or does after, "revoked" means that nobody got in.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignupAsync_AccountCannotBeRecorded_IsTakenBack_SoThatARevokeAlwaysHolds(bool revokedMeanwhile)
    {
        var store = new HookedStore { FailBinds = 99 };
        var (svc, kc, _, audit, _) = Invitable(store: store);
        var invite = await svc.CreateInvitationAsync("acme", "admin", "bob@acme.test", TimeSpan.FromHours(1), Admin);
        kc.CreateUserAsync(default!, default!, default!, default!, default, default, default).ReturnsForAnyArgs(async _ =>
        {
            if (revokedMeanwhile) { (await svc.RevokeInvitationAsync("acme", invite.Id, Admin)).ShouldBeTrue(); }
            return "kc-bob";
        });

        var error = await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token)));

        error.Message.ShouldBe(TenantSignupService.NotFinished);
        await kc.Received(1).DeleteUserAsync("kc-bob", CancellationToken.None);
        audit.Entries.ShouldContain(e => e.UserId == "kc-bob" && e.Target!.EndsWith("reason=account_not_recorded", StringComparison.Ordinal));
        audit.Actions.ShouldNotContain(AuditActions.InvitationAccepted);
        store.FailBinds = 0;
        if (!revokedMeanwhile)
        {
            // The link works again once the database does.
            (await svc.PreviewInvitationAsync(invite.Token))!.Status.ShouldBe(InvitationStatus.Pending);
            (await svc.RevokeInvitationAsync("acme", invite.Id, Admin)).ShouldBeTrue();
        }
        (await svc.PreviewInvitationAsync(invite.Token))!.Status.ShouldBe(InvitationStatus.Revoked);
    }

    // One dropped connection is no reason to throw an account away.
    [Fact]
    public async Task SignupAsync_RecordingTheAccountFailsOnce_IsTriedAgain()
    {
        var store = new HookedStore { FailBinds = 1 };
        var (svc, kc, _, _, _) = Invitable(store: store);
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);

        (await svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token))).KeycloakUserId.ShouldBe("kc-bob");

        await kc.DidNotReceiveWithAnyArgs().DeleteUserAsync(default!);
        (await svc.RevokeInvitationAsync("acme", invite.Id, Admin)).ShouldBeFalse();   // used: the row knows the account
    }

    // The visitor hangs up right after the invitation was read: the refusal is on the trail all the same. It stands for an hour
    // of attempts, so losing it would hide them all.
    [Fact]
    public async Task SignupAsync_RefusedWhileTheCallerHangsUp_IsAuditedAnyway()
    {
        using var caller = new CancellationTokenSource();
        var store = new HookedStore();
        var (svc, _, _, audit, _) = Invitable(store: store);
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);
        store.AfterGet = caller.Cancel;

        await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("eve", "eve@evil.test", invite.Token), caller.Token));

        audit.Entries.ShouldContain(e => e.Action == AuditActions.InvitationRefused && e.Target!.EndsWith("reason=EmailMismatch", StringComparison.Ordinal));
    }

    // The service lives for one request, the count of wrong addresses must not.
    [Fact]
    public async Task Invitation_GuessesOverManyRequests_AreCountedTogether()
    {
        var store = new InMemoryInvitationStore();
        var dp = new EphemeralDataProtectionProvider();
        var (minting, _, _, _, _) = Invitable(dp, store);
        var invite = await minting.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);

        for (var i = 0; i < InvitationAttempts.MaxWrongAddresses; i++)
        {
            var (perRequest, _, _, _, _) = Invitable(dp, store);
            await Should.ThrowAsync<InvalidOperationException>(() => perRequest.SignupAsync(Join("eve", $"b{i}@acme.test", invite.Token)));
        }

        var (next, _, _, _, _) = Invitable(dp, store);
        (await Should.ThrowAsync<InvalidOperationException>(() => next.SignupAsync(Join("eve", "bob@acme.test", invite.Token))))
            .Message.ShouldBe(InvitationRules.Describe(InvitationAcceptance.TooManyTries));
    }

    // Keycloak never answered: an account may exist, so for the administrator the invitation is used, not revocable.
    [Fact]
    public async Task RevokeInvitationAsync_LongAfterAnAcceptThatNeverFinished_ReturnsFalse()
    {
        var (svc, kc, _, _, clock) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);
        kc.CreateUserAsync(default!, default!, default!, default!, default, default, default).ThrowsAsyncForAnyArgs(new TaskCanceledException("timeout"));
        await Should.ThrowAsync<OperationCanceledException>(() => svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token)));

        clock.Advance(InvitationRules.AcceptInProgress);

        (await svc.RevokeInvitationAsync("acme", invite.Id, Admin)).ShouldBeFalse();
        (await svc.PreviewInvitationAsync(invite.Token))!.Status.ShouldBe(InvitationStatus.Accepted);
    }

    // #337: a used link hammered from outside leaves one row an hour in a trail nobody can delete from.
    [Fact]
    public async Task SignupAsync_RefusedOverAndOver_AuditsOneRowPerHour_ThatSaysHowMany()
    {
        var (svc, _, _, audit, clock) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(5), Admin);
        await svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token));

        for (var i = 0; i < 40; i++) { await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join($"eve{i}", "bob@acme.test", invite.Token))); }
        Refusals().ShouldHaveSingleItem().ShouldEndWith("reason=AlreadyUsed");

        clock.Advance(InvitationAttempts.Window);
        await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("eve", "bob@acme.test", invite.Token)));
        Refusals().Count.ShouldBe(2);
        Refusals()[1].ShouldEndWith("reason=AlreadyUsed,unrecorded_before=39");

        List<string> Refusals() => [.. audit.Entries.Where(e => e.Action == AuditActions.InvitationRefused).Select(e => e.Target!)];
    }

    // #337: whoever holds the link can't read the address from it, nor try addresses without end.
    [Fact]
    public async Task Invitation_LinkHolder_NeitherReadsNorGuessesTheAddress()
    {
        var (svc, kc, _, _, clock) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(5), Admin);

        JsonSerializer.Serialize(await svc.PreviewInvitationAsync(invite.Token), WebJson).ShouldNotContain("bob", Case.Insensitive);
        for (var i = 0; i < InvitationAttempts.MaxWrongAddresses; i++) { await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("eve", $"b{i}@acme.test", invite.Token))); }
        var closed = await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("eve", "bob@acme.test", invite.Token)));

        closed.Message.ShouldBe(InvitationRules.Describe(InvitationAcceptance.TooManyTries));
        await kc.DidNotReceiveWithAnyArgs().CreateUserAsync(default!, default!, default!, default!, default);
        clock.Advance(InvitationAttempts.Window);
        (await svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token))).Mode.ShouldBe(SignupMode.Invite);
    }

    [Fact]
    public async Task SignupAsync_ExpiredInvitation_IsRefused()
    {
        var (svc, kc, _, _, clock) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(2), Admin);

        clock.Advance(TimeSpan.FromHours(2));

        (await svc.PreviewInvitationAsync(invite.Token))!.Status.ShouldBe(InvitationStatus.Expired);
        var error = await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token)));
        error.Message.ShouldBe(InvitationRules.Describe(InvitationAcceptance.Expired));
        await kc.DidNotReceiveWithAnyArgs().CreateUserAsync(default!, default!, default!, default!, default);
    }

    // Keycloak refused the account (a taken username): the invitation goes back to pending so the invitee can retry.
    [Fact]
    public async Task SignupAsync_AccountCreationFails_ReleasesTheInvitation()
    {
        var (svc, kc, _, audit, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);
        kc.CreateUserAsync("taken", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Keycloak create-user failed (409): User exists with same username"));

        await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("taken", "bob@acme.test", invite.Token)));
        (await svc.PreviewInvitationAsync(invite.Token))!.Status.ShouldBe(InvitationStatus.Pending);

        (await svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token))).Mode.ShouldBe(SignupMode.Invite);
        (await svc.PreviewInvitationAsync(invite.Token))!.Status.ShouldBe(InvitationStatus.Accepted);
        audit.Entries.ShouldContain(e => e.Action == AuditActions.InvitationRefused && e.Target!.Contains("reason=account_not_created", StringComparison.Ordinal));
    }

    // The claim is the point of no return: the invitee dropping the connection (RequestAborted) must not reach Keycloak
    // half-way, and a cancellation that still surfaces (an HttpClient timeout) may mean the account exists — the
    // invitation stays used rather than offering a second account on the same link.
    [Fact]
    public async Task SignupAsync_AccountCreationCancelled_RunsWithoutTheRequestToken_AndKeepsTheInvitationUsed()
    {
        var (svc, kc, _, audit, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();
        kc.CreateUserAsync(default!, default!, default!, default!, default, default, default)
            .ThrowsAsyncForAnyArgs(new OperationCanceledException("The request was aborted after Keycloak created the user."));

        await Should.ThrowAsync<OperationCanceledException>(() => svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token), aborted.Token));

        await kc.Received(1).CreateUserAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<bool>(), Arg.Any<string?>(), CancellationToken.None);
        (await svc.PreviewInvitationAsync(invite.Token))!.Status.ShouldBe(InvitationStatus.Accepted);
        audit.Entries.ShouldContain(e => e.Action == AuditActions.InvitationRefused && e.Target!.Contains("reason=account_unrecorded", StringComparison.Ordinal));
        await Should.ThrowAsync<InvalidOperationException>(() => svc.SignupAsync(Join("bob2", "bob@acme.test", invite.Token)));
    }

    // Nobody knows whether there is an account: the trail names it, so that somebody can look.
    [Theory]
    [InlineData("bob", "bob")]
    [InlineData("bob\nforged line", null)]
    public async Task SignupAsync_KeycloakNeverSaid_TheTrailNamesTheAccountThatMayExist(string username, string? named)
    {
        var (svc, kc, _, audit, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);
        kc.CreateUserAsync(default!, default!, default!, default!, default, default, default)
            .ThrowsAsyncForAnyArgs(KeycloakUserLeftBehindException.Unknown(username + new string('x', named is null ? 400 : 0), new TimeoutException()));

        var error = await Should.ThrowAsync<KeycloakUserLeftBehindException>(() => svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token)));

        SignupErrors.ForPublic(error).ShouldBe(SignupErrors.Unconfirmed);
        var row = audit.Entries.Single(e => e.Action == AuditActions.InvitationRefused);
        row.UserId.ShouldBeNull();
        var target = row.Target.ShouldNotBeNull();
        target.ShouldContain("reason=account_unrecorded,username=" + (named ?? "bob"));
        target.ShouldNotContain("\n");
        target.Length.ShouldBeLessThan(256);   // the column's length: a longer row would not be written at all
        (await svc.PreviewInvitationAsync(invite.Token))!.Status.ShouldBe(InvitationStatus.Accepted);
    }

    // Keycloak created the account, the rest failed and the compensating delete failed too: the account is there, so
    // the invitation stays used and the audit row names the account for the operator.
    [Fact]
    public async Task SignupAsync_AccountLeftBehindInKeycloak_KeepsTheInvitationUsed_AndAuditsTheAccount()
    {
        var (svc, kc, _, audit, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "member", "bob@acme.test", TimeSpan.FromHours(1), Admin);
        kc.CreateUserAsync(default!, default!, default!, default!, default, default, default)
            .ThrowsAsyncForAnyArgs(KeycloakUserLeftBehindException.For("u-stuck", new InvalidOperationException("Keycloak grant-roles failed (500): boom")));

        await Should.ThrowAsync<KeycloakUserLeftBehindException>(() => svc.SignupAsync(Join("bob", "bob@acme.test", invite.Token)));

        (await svc.PreviewInvitationAsync(invite.Token))!.Status.ShouldBe(InvitationStatus.Accepted);
        audit.Entries.ShouldContain(e => e.Action == AuditActions.InvitationRefused && e.UserId == "u-stuck"
            && e.Target!.Contains("reason=account_unrecorded", StringComparison.Ordinal));
        await kc.DidNotReceiveWithAnyArgs().DeleteUserAsync(default!);
    }

    [Theory]
    [InlineData("owner", "bob@acme.test", 1)]
    [InlineData("member", "", 1)]
    [InlineData("member", "not-an-address", 1)]
    [InlineData("member", "bob@acme.test", 0)]
    [InlineData("member", "bob@acme.test", 169)]
    public async Task CreateInvitationAsync_BadRoleAddressOrLifetime_Throws(string role, string email, int hours)
    {
        var (svc, _, _, _, _) = Invitable();
        await Should.ThrowAsync<ArgumentException>(() =>
            svc.CreateInvitationAsync("acme", role, email, TimeSpan.FromHours(hours), Admin));
        (await svc.ListInvitationsAsync("acme")).ShouldBeEmpty();
    }

    [Fact]
    public async Task CreateInvitationAsync_IsListedAndAudited()
    {
        var (svc, _, _, audit, _) = Invitable();
        var invite = await svc.CreateInvitationAsync("acme", "admin", " carol@acme.test ", TimeSpan.FromHours(3), Admin);

        var listed = (await svc.ListInvitationsAsync("acme")).ShouldHaveSingleItem();
        listed.Id.ShouldBe(invite.Id);
        listed.Email.ShouldBe("carol@acme.test");
        listed.Role.ShouldBe("admin");
        listed.CreatedBy.ShouldBe("admin-1");
        listed.Status.ShouldBe(InvitationStatus.Pending);
        (await svc.ListInvitationsAsync("other")).ShouldBeEmpty();
        audit.Entries.ShouldContain(e => e.Action == AuditActions.InvitationMinted && e.TenantId == "acme"
            && e.Target!.Contains("email=carol@acme.test", StringComparison.Ordinal) && e.UserAgent == "tests");
    }

    // ── helpers ──

    private static TenantSignupRequest Join(string username, string? email, string token)
        => new(username, ValidPassword, email, TenantId: null, TenantName: null, InviteToken: token);

    // These tests exercise the open-signup modes, so the platform setting is on (GAP-01: it is off by default outside
    // Development, and the service fails closed without a settings registry — see OpenSignupAndAzureEndpointTests).
    private static TenantSignupService NewService(ITenantsRepository repo, IKeycloakAdminClient kc) =>
        new(repo, kc, new CapturingAuditLog(), new EphemeralDataProtectionProvider(), NullLogger<TenantSignupService>.Instance, new OpenSignupSettings());

    private static (TenantSignupService Service, IKeycloakAdminClient Kc, FakeRepo Repo, CapturingAuditLog Audit, ManualClock Clock) Invitable(
        IDataProtectionProvider? dp = null, IInvitationStore? store = null)
    {
        var repo = new FakeRepo();
        repo.Records["acme"] = new TenantRecord("acme", "Acme", DateTimeOffset.UtcNow);
        var kc = Substitute.For<IKeycloakAdminClient>();
        kc.CreateUserAsync(default!, default!, default!, default!, default, default, default)
            .ReturnsForAnyArgs(ci => Task.FromResult("kc-" + ci.ArgAt<string>(0)));
        var audit = new CapturingAuditLog();
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 3, 9, 0, 0, TimeSpan.Zero));
        var svc = new TenantSignupService(repo, kc, audit, dp ?? new EphemeralDataProtectionProvider(), NullLogger<TenantSignupService>.Instance,
            new OpenSignupSettings(), store ?? new InMemoryInvitationStore(), clock);
        return (svc, kc, repo, audit, clock);
    }

    // ISettings is ValueTask-returning — a hand-written fake, never substituted.
    private sealed class OpenSignupSettings : AgentOs.Domain.Configuration.ISettings
    {
        public long Version => 0;

        public ValueTask<AgentOs.Domain.Configuration.SettingValue> GetAsync(string key, string? tenantId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new AgentOs.Domain.Configuration.SettingValue("true", AgentOs.Domain.Configuration.SettingSource.Platform));

        public ValueTask<IReadOnlyList<AgentOs.Domain.Configuration.SettingView>> ListAsync(string? tenantId, string? category = null, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<AgentOs.Domain.Configuration.SettingView>>([]);

        public ValueTask<AgentOs.Domain.Configuration.SettingWriteResult> SetAsync(
            string key, string? value, AgentOs.Domain.Configuration.SettingScope scope, string? tenantId, string actor, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(AgentOs.Domain.Configuration.SettingWriteResult.Success);
    }

    private sealed class CapturingAuditLog : IAuditLog
    {
        private readonly ConcurrentQueue<AuditEntry> _entries = new();

        public IReadOnlyList<AuditEntry> Entries => [.. _entries];

        public IReadOnlyList<string> Actions => [.. _entries.Select(e => e.Action)];

        public Task WriteAsync(AuditEntry entry, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _entries.Enqueue(entry);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AuditEntry>> ListAsync(string tenantId, int max = 100, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AuditEntry>>([.. _entries.Where(e => e.TenantId == tenantId)]);
    }

    // The in-process store, with a database that can drop a bind and a caller that can hang up after the first read.
    private sealed class HookedStore : IInvitationStore
    {
        private readonly InMemoryInvitationStore _inner = new();

        public int FailBinds { get; set; }

        public Action AfterGet { get; set; } = () => { };

        public async Task<InvitationRecord?> GetAsync(string tenantId, Guid id, CancellationToken ct = default)
        {
            var found = await _inner.GetAsync(tenantId, id, ct);
            AfterGet();
            return found;
        }

        public Task<bool> CompleteAsync(string tenantId, Guid id, string userId, CancellationToken ct = default)
            => FailBinds-- > 0 ? throw new TimeoutException("The connection is gone.") : _inner.CompleteAsync(tenantId, id, userId, ct);

        public Task AddAsync(InvitationRecord invitation, CancellationToken ct = default) => _inner.AddAsync(invitation, ct);

        public Task<IReadOnlyList<InvitationRecord>> ListAsync(string tenantId, int max, CancellationToken ct = default) => _inner.ListAsync(tenantId, max, ct);

        public Task<bool> TryClaimAsync(string tenantId, Guid id, DateTimeOffset now, CancellationToken ct = default) => _inner.TryClaimAsync(tenantId, id, now, ct);

        public Task ReleaseAsync(string tenantId, Guid id, CancellationToken ct = default) => _inner.ReleaseAsync(tenantId, id, ct);

        public Task<bool> TryRevokeAsync(string tenantId, Guid id, DateTimeOffset now, string? revokedBy, CancellationToken ct = default)
            => _inner.TryRevokeAsync(tenantId, id, now, revokedBy, ct);
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    // The pre-upgrade (v1) invitation payload: stateless, no id.
    private sealed record LegacyPayload(string TenantId, string Role, string? Email, DateTimeOffset IssuedAtUtc);

    private sealed class FakeRepo : ITenantsRepository
    {
        public Dictionary<string, TenantRecord> Records { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<TenantRecord>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TenantRecord>>([.. Records.Values]);

        public Task<TenantRecord?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Records.TryGetValue(id, out var r) ? r : null);

        public Task AddAsync(TenantRecord tenant, CancellationToken ct = default)
        {
            Records[tenant.Id] = tenant;
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingRepo : ITenantsRepository
    {
        public Task<IReadOnlyList<TenantRecord>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TenantRecord>>([]);

        public Task<TenantRecord?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult<TenantRecord?>(null);

        public Task AddAsync(TenantRecord tenant, CancellationToken ct = default) =>
            throw new InvalidOperationException("simulated DB failure");
    }
}
