using System.Security.Cryptography;

namespace OtakKvm.Transport.Native.Pairing;

/// <summary>
/// Generates the 6-digit invitation codes used to bootstrap trust between
/// two otak-kvm peers. The code is shown on the inviter and typed on the
/// joiner; it is the password of a SPAKE2 run (<see cref="Spake2"/>) and
/// never crosses the wire (#28).
/// </summary>
/// <remarks>
/// 6 digits is about 20 bits. SPAKE2 gives an attacker one guess per
/// attempt and nothing to test offline, and <see cref="PairingService"/>
/// allows <see cref="PairingService.MaxAttempts"/> attempts per invitation
/// within a 2-minute TTL. After pairing, the SPKI fingerprint is pinned in
/// <see cref="PeerCertificateStore"/> and the code is never used again.
/// </remarks>
public static class PairingPinService
{
    public const int PinLength = 6;

    /// <summary>
    /// Generate a cryptographically-random 6-digit code. Leading zeros
    /// are preserved ("000123" is a valid code).
    /// </summary>
    public static string GeneratePin()
    {
        var value = RandomNumberGenerator.GetInt32(0, 1_000_000);
        return value.ToString("D" + PinLength);
    }
}
