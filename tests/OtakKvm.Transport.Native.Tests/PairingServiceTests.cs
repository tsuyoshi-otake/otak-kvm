using OtakKvm.Transport.Native.Pairing;

namespace OtakKvm.Transport.Native.Tests;

/// <summary>
/// #28: one open invitation, at most <see cref="PairingService.MaxAttempts"/>
/// attempts on it, closed by the last failure, consumed by the first
/// completion, and each attempt ends exactly once.
/// </summary>
public sealed class PairingServiceTests
{
    [Fact]
    public void NewInvitation_ReplacesTheOpenOne_AndItsAttemptsCannotComplete()
    {
        var pairing = new PairingService();
        var first = pairing.CreateInvitation("x");
        pairing.TryBeginAttempt(out var stale, out _).ShouldBeTrue();
        stale.Invitation.ShouldBe(first);

        var second = pairing.CreateInvitation("x");

        pairing.OpenInvitation.ShouldBe(second);
        pairing.AttemptsLeft.ShouldBe(PairingService.MaxAttempts, "the new invitation starts with all its attempts");
        stale.TryComplete().ShouldBeFalse();
        stale.Fail().ShouldBeFalse("the attempt already ended");
        pairing.OpenInvitation.ShouldBe(second);
    }

    [Fact]
    public void Attempts_AreLimited_EvenBeforeAnyFails()
    {
        var pairing = new PairingService();
        pairing.CreateInvitation("x");

        for (var left = PairingService.MaxAttempts - 1; left >= 0; left--)
        {
            pairing.TryBeginAttempt(out var attempt, out var refusal).ShouldBeTrue();
            attempt.AttemptsLeft.ShouldBe(left);
            refusal.ShouldBe(PairingAttemptRefusal.None);
            pairing.AttemptsLeft.ShouldBe(left);
        }

        pairing.TryBeginAttempt(out var extra, out var exhausted).ShouldBeFalse();
        extra.ShouldBeNull();
        exhausted.ShouldBe(PairingAttemptRefusal.AttemptsExhausted);
        pairing.OpenInvitation.ShouldNotBeNull("attempts in progress can still complete");
    }

    [Fact]
    public void LastAllowedFailure_ClosesTheInvitation_Once()
    {
        var pairing = new PairingService();
        pairing.CreateInvitation("x");
        var attempts = Enumerable.Range(0, PairingService.MaxAttempts).Select(_ => Begin(pairing)).ToList();

        foreach (var attempt in attempts.SkipLast(1))
        {
            attempt.Fail().ShouldBeFalse();
            pairing.OpenInvitation.ShouldNotBeNull();
        }

        attempts[^1].Fail().ShouldBeTrue();
        attempts[^1].Fail().ShouldBeFalse("an attempt ends once");
        pairing.OpenInvitation.ShouldBeNull();
        pairing.AttemptsLeft.ShouldBe(0);
        pairing.TryBeginAttempt(out _, out var refusal).ShouldBeFalse();
        refusal.ShouldBe(PairingAttemptRefusal.NoInvitation);
    }

    [Fact]
    public void Completion_ConsumesTheInvitation_AndEndsTheOtherAttempts()
    {
        var pairing = new PairingService();
        pairing.CreateInvitation("x");
        var winner = Begin(pairing);
        var other = Begin(pairing);

        winner.TryComplete().ShouldBeTrue();

        winner.TryComplete().ShouldBeFalse("an attempt ends once");
        winner.Fail().ShouldBeFalse();
        other.TryComplete().ShouldBeFalse();
        other.Fail().ShouldBeFalse();
        pairing.OpenInvitation.ShouldBeNull();
        pairing.TryBeginAttempt(out _, out var refusal).ShouldBeFalse();
        refusal.ShouldBe(PairingAttemptRefusal.NoInvitation);
    }

    [Fact]
    public void FailuresOfAReplacedInvitation_DoNotCloseTheNewOne()
    {
        var pairing = new PairingService();
        pairing.CreateInvitation("x");
        var attempts = Enumerable.Range(0, PairingService.MaxAttempts).Select(_ => Begin(pairing)).ToList();
        foreach (var attempt in attempts.SkipLast(1))
        {
            attempt.Fail();
        }

        var replacement = pairing.CreateInvitation("x");

        attempts[^1].Fail().ShouldBeFalse();
        pairing.OpenInvitation.ShouldBe(replacement);
    }

    [Fact]
    public void ExpiredInvitation_IsClosed_AndItsAttemptsCannotComplete()
    {
        var now = DateTimeOffset.UtcNow;
        var pairing = new PairingService(now: () => now, ttl: TimeSpan.FromSeconds(10));
        var invitation = pairing.CreateInvitation("x");
        var attempt = Begin(pairing);

        now = invitation.ExpiresAtUtc + TimeSpan.FromSeconds(1);

        pairing.OpenInvitation.ShouldBeNull();
        pairing.AttemptsLeft.ShouldBe(0);
        attempt.TryComplete().ShouldBeFalse();
        pairing.TryBeginAttempt(out _, out var refusal).ShouldBeFalse();
        refusal.ShouldBe(PairingAttemptRefusal.NoInvitation);
    }

    [Fact]
    public void Cancel_ClosesOnlyTheMatchingInvitation()
    {
        var pairing = new PairingService();
        var invitation = pairing.CreateInvitation("x");
        var attempt = Begin(pairing);
        var otherCode = invitation.Pin == "000000" ? "000001" : "000000";

        pairing.Cancel(otherCode).ShouldBeFalse();
        pairing.OpenInvitation.ShouldBe(invitation);

        pairing.Cancel(invitation.Pin).ShouldBeTrue();
        pairing.OpenInvitation.ShouldBeNull();
        attempt.TryComplete().ShouldBeFalse();
        pairing.Cancel(invitation.Pin).ShouldBeFalse();
    }

    [Fact]
    public void NoInvitation_StartsNoAttempt()
    {
        var pairing = new PairingService();

        pairing.OpenInvitation.ShouldBeNull();
        pairing.AttemptsLeft.ShouldBe(0);
        pairing.TryBeginAttempt(out var attempt, out var refusal).ShouldBeFalse();
        attempt.ShouldBeNull();
        refusal.ShouldBe(PairingAttemptRefusal.NoInvitation);
    }

    private static PairingAttempt Begin(PairingService pairing)
    {
        pairing.TryBeginAttempt(out var attempt, out _).ShouldBeTrue();
        return attempt;
    }
}
