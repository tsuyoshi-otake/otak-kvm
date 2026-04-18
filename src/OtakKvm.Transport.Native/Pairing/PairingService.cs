using System.Collections.Concurrent;

namespace OtakKvm.Transport.Native.Pairing;

/// <summary>
/// In-memory ledger of currently-valid pairing invitations. The inviter
/// calls <see cref="CreateInvitation"/> to mint a PIN; the server's
/// incoming pairing handler calls <see cref="TryConsume"/> to validate a
/// joiner's PIN. Invitations expire after the configured TTL (default
/// 2 minutes) so a leaked PIN has a limited attack window.
/// </summary>
/// <remarks>
/// The service is thread-safe; both the UI (via IPC) and the QUIC server
/// accept loop poke at it concurrently.
/// </remarks>
public sealed class PairingService
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, PairingInvitation> _invitations = new();
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeSpan _ttl;

    public PairingService(
        Func<DateTimeOffset>? now = null,
        TimeSpan? ttl = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _ttl = ttl ?? DefaultTtl;
    }

    /// <summary>
    /// Create a fresh invitation, generating a random 6-digit PIN. The PIN
    /// is unique across currently-active invitations (collisions are
    /// re-rolled). Returns the full invitation so the UI can show the PIN
    /// and the remaining TTL.
    /// </summary>
    public PairingInvitation CreateInvitation(string displayName)
    {
        ArgumentNullException.ThrowIfNull(displayName);

        SweepExpired();
        for (var i = 0; i < 10; i++)
        {
            var pin = PairingPinService.GeneratePin();
            var now = _now();
            var invitation = new PairingInvitation(
                pin, displayName, now, now + _ttl);

            if (_invitations.TryAdd(pin, invitation))
            {
                return invitation;
            }
        }

        throw new InvalidOperationException(
            "Could not mint a unique pairing PIN after 10 attempts.");
    }

    /// <summary>
    /// Validate the joiner's PIN. Consumes the invitation on success so it
    /// can't be replayed. Returns <see langword="false"/> if the PIN is
    /// unknown or expired.
    /// </summary>
    public bool TryConsume(string pin, out PairingInvitation? invitation)
    {
        invitation = null;
        if (string.IsNullOrEmpty(pin))
        {
            return false;
        }

        if (!_invitations.TryRemove(pin, out var found))
        {
            return false;
        }

        if (found.IsExpired(_now()))
        {
            return false;
        }

        invitation = found;
        return true;
    }

    public bool Cancel(string pin) => _invitations.TryRemove(pin, out _);

    public IReadOnlyCollection<PairingInvitation> ActiveInvitations()
    {
        SweepExpired();
        return _invitations.Values.ToArray();
    }

    public bool HasActiveInvitations => ActiveInvitations().Count > 0;

    private void SweepExpired()
    {
        var now = _now();
        foreach (var (pin, invitation) in _invitations)
        {
            if (invitation.IsExpired(now))
            {
                _invitations.TryRemove(pin, out _);
            }
        }
    }
}
