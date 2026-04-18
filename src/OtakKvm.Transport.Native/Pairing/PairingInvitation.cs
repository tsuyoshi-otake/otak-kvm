namespace OtakKvm.Transport.Native.Pairing;

/// <summary>
/// One active invitation — a PIN the inviter has generated and is waiting
/// for a joiner to present. Invitations expire after a short TTL so a
/// leaked PIN can't be used long after the user stopped watching the UI.
/// </summary>
public sealed record PairingInvitation(
    string Pin,
    string DisplayName,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc)
{
    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAtUtc;
}
