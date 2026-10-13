using System.Diagnostics.CodeAnalysis;

namespace OtakKvm.Transport.Native.Pairing;

/// <summary>
/// The one pairing invitation this host has open, if any. The inviter calls
/// <see cref="CreateInvitation"/> to mint a code (replacing any invitation
/// still open); every pairing request that reaches the listener starts an
/// attempt (<see cref="TryBeginAttempt"/>), and the first attempt that proves
/// the code consumes the invitation. An invitation allows at most
/// <see cref="MaxAttempts"/> attempts and expires after its TTL (default
/// 2 minutes), so a guesser gets at most five tries of a 6-digit code per
/// invitation (#28).
/// </summary>
/// <remarks>
/// The service is thread-safe; both the UI (via IPC) and the QUIC server's
/// connection handlers call it concurrently.
/// </remarks>
public sealed class PairingService
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(2);

    /// <summary>Attempts one invitation allows, successful or not.</summary>
    public const int MaxAttempts = 5;

    private readonly Lock _gate = new();
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeSpan _ttl;
    private OpenEntry? _open;

    public PairingService(
        Func<DateTimeOffset>? now = null,
        TimeSpan? ttl = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _ttl = ttl ?? DefaultTtl;
    }

    /// <summary>
    /// The open invitation; <see langword="null"/> when none was created, or
    /// it was used, cancelled, replaced, closed after <see cref="MaxAttempts"/>
    /// failed attempts, or has expired.
    /// </summary>
    public PairingInvitation? OpenInvitation
    {
        get
        {
            lock (_gate)
            {
                return CurrentLocked()?.Invitation;
            }
        }
    }

    /// <summary>
    /// Attempts the open invitation still allows; 0 when none is open. While
    /// this is above 0 the listener lets an unpinned certificate through TLS
    /// so that its pairing request can be heard.
    /// </summary>
    public int AttemptsLeft
    {
        get
        {
            lock (_gate)
            {
                return CurrentLocked() is { } open ? MaxAttempts - open.Started : 0;
            }
        }
    }

    /// <summary>
    /// Create a fresh invitation with a random 6-digit code, replacing any
    /// invitation still open (its attempts in progress can no longer
    /// complete). Returns it so the UI can show the code and the expiry.
    /// </summary>
    public PairingInvitation CreateInvitation(string displayName)
    {
        ArgumentNullException.ThrowIfNull(displayName);

        var now = _now();
        var invitation = new PairingInvitation(
            PairingPinService.GeneratePin(), displayName, now, now + _ttl);
        lock (_gate)
        {
            _open = new OpenEntry(invitation);
        }

        return invitation;
    }

    /// <summary>Close the open invitation if its code is <paramref name="pin"/>.</summary>
    public bool Cancel(string pin)
    {
        lock (_gate)
        {
            if (CurrentLocked() is not { } open || !string.Equals(open.Invitation.Pin, pin, StringComparison.Ordinal))
            {
                return false;
            }

            _open = null;
            return true;
        }
    }

    /// <summary>
    /// Start an attempt on the open invitation; call it before any work the
    /// request costs. False when no invitation is open
    /// (<see cref="PairingAttemptRefusal.NoInvitation"/>) or it has already
    /// started <see cref="MaxAttempts"/> attempts
    /// (<see cref="PairingAttemptRefusal.AttemptsExhausted"/>). The caller
    /// must end a started attempt with <see cref="PairingAttempt.TryComplete"/>
    /// or <see cref="PairingAttempt.Fail"/>.
    /// </summary>
    public bool TryBeginAttempt(
        [NotNullWhen(true)] out PairingAttempt? attempt,
        out PairingAttemptRefusal refusal)
    {
        lock (_gate)
        {
            attempt = null;
            if (CurrentLocked() is not { } open)
            {
                refusal = PairingAttemptRefusal.NoInvitation;
                return false;
            }

            if (open.Started >= MaxAttempts)
            {
                refusal = PairingAttemptRefusal.AttemptsExhausted;
                return false;
            }

            open.Started++;
            attempt = new PairingAttempt(this, open, MaxAttempts - open.Started);
            refusal = PairingAttemptRefusal.None;
            return true;
        }
    }

    internal bool Complete(PairingAttempt attempt)
    {
        lock (_gate)
        {
            if (attempt.Ended)
            {
                return false;
            }

            attempt.Ended = true;
            if (!ReferenceEquals(CurrentLocked(), attempt.Entry))
            {
                return false;
            }

            _open = null;
            return true;
        }
    }

    internal bool Fail(PairingAttempt attempt)
    {
        lock (_gate)
        {
            if (attempt.Ended)
            {
                return false;
            }

            attempt.Ended = true;
            attempt.Entry.Failed++;
            if (attempt.Entry.Failed < MaxAttempts || !ReferenceEquals(CurrentLocked(), attempt.Entry))
            {
                return false;
            }

            _open = null;
            return true;
        }
    }

    private OpenEntry? CurrentLocked()
    {
        if (_open is not null && _open.Invitation.IsExpired(_now()))
        {
            _open = null;
        }

        return _open;
    }

    /// <summary>An open invitation and its attempt counts; guarded by the service's lock.</summary>
    internal sealed class OpenEntry(PairingInvitation invitation)
    {
        public PairingInvitation Invitation { get; } = invitation;

        public int Started { get; set; }

        public int Failed { get; set; }
    }
}

/// <summary>Why <see cref="PairingService.TryBeginAttempt"/> started no attempt.</summary>
public enum PairingAttemptRefusal
{
    None,

    /// <summary>No invitation is open (none was created, or it was used, cancelled, closed or expired).</summary>
    NoInvitation,

    /// <summary>The open invitation has started all its attempts.</summary>
    AttemptsExhausted,
}

/// <summary>
/// One attempt on an invitation. It ends exactly once: the first of
/// <see cref="TryComplete"/> and <see cref="Fail"/> decides, and later calls
/// change nothing and return <see langword="false"/>.
/// </summary>
public sealed class PairingAttempt
{
    private readonly PairingService _service;

    internal PairingAttempt(PairingService service, PairingService.OpenEntry entry, int attemptsLeft)
    {
        _service = service;
        Entry = entry;
        AttemptsLeft = attemptsLeft;
    }

    /// <summary>The invitation this attempt tries; its code is the SPAKE2 password.</summary>
    public PairingInvitation Invitation => Entry.Invitation;

    /// <summary>Attempts the invitation allows after this one.</summary>
    public int AttemptsLeft { get; }

    internal PairingService.OpenEntry Entry { get; }

    // Guarded by the service's lock.
    internal bool Ended { get; set; }

    /// <summary>
    /// The joiner proved the code: consume the invitation. False when the
    /// invitation is no longer the open one (replaced, cancelled, expired,
    /// closed or already used) or the attempt has already ended.
    /// </summary>
    public bool TryComplete() => _service.Complete(this);

    /// <summary>
    /// The attempt failed. True only when this failure was the invitation's
    /// last allowed attempt and closed it.
    /// </summary>
    public bool Fail() => _service.Fail(this);
}
