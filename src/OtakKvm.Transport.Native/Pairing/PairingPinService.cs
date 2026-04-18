using System.Security.Cryptography;
using System.Text;

namespace OtakKvm.Transport.Native.Pairing;

/// <summary>
/// Generates and verifies the 6-digit PINs used to bootstrap trust
/// between two otak-kvm peers. A PIN is shown on one side, typed on the
/// other; both sides then feed PIN || self-pubkey || peer-pubkey into
/// HKDF-SHA256 and exchange the resulting MAC. Equal MACs mean the PIN
/// was entered correctly, which in turn means the pubkeys haven't been
/// MITM'd.
/// </summary>
/// <remarks>
/// <para>
/// 6 digits is 20 bits of entropy — not enough to prevent offline
/// guessing long-term, but more than enough for a single-use
/// confirmation against an attacker that must be active on-path
/// <i>during</i> the 30-second pairing window. After pairing, the SPKI
/// fingerprint is pinned in <see cref="PeerCertificateStore"/> and the
/// PIN is never used again.
/// </para>
/// </remarks>
public static class PairingPinService
{
    public const int PinLength = 6;
    private const string Info = "otak-kvm/pairing/v1";

    /// <summary>
    /// Generate a cryptographically-random 6-digit PIN. Leading zeros
    /// are preserved ("000123" is a valid PIN).
    /// </summary>
    public static string GeneratePin()
    {
        var value = RandomNumberGenerator.GetInt32(0, 1_000_000);
        return value.ToString("D" + PinLength);
    }

    /// <summary>
    /// Derive the confirmation MAC that each side sends during pairing.
    /// MAC = HKDF-SHA256(ikm = PIN, salt = sortedPubKeys, info = "otak-kvm/pairing/v1",
    ///                 length = 16).
    /// Sorted concatenation of pubkeys makes the MAC symmetric — both
    /// sides compute the same value without needing to know who goes first.
    /// </summary>
    public static byte[] ComputeConfirmationMac(
        string pin,
        ReadOnlySpan<byte> selfPublicKey,
        ReadOnlySpan<byte> peerPublicKey)
    {
        ArgumentNullException.ThrowIfNull(pin);

        var pinBytes = Encoding.UTF8.GetBytes(pin);
        Span<byte> sortedSalt = stackalloc byte[selfPublicKey.Length + peerPublicKey.Length];
        if (CompareKeys(selfPublicKey, peerPublicKey) <= 0)
        {
            selfPublicKey.CopyTo(sortedSalt);
            peerPublicKey.CopyTo(sortedSalt[selfPublicKey.Length..]);
        }
        else
        {
            peerPublicKey.CopyTo(sortedSalt);
            selfPublicKey.CopyTo(sortedSalt[peerPublicKey.Length..]);
        }

        var info = Encoding.UTF8.GetBytes(Info);
        return HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            ikm: pinBytes,
            outputLength: 16,
            salt: sortedSalt.ToArray(),
            info: info);
    }

    /// <summary>
    /// Constant-time comparison of two MACs.
    /// </summary>
    public static bool VerifyMac(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual) =>
        CryptographicOperations.FixedTimeEquals(expected, actual);

    private static int CompareKeys(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var len = Math.Min(a.Length, b.Length);
        for (var i = 0; i < len; i++)
        {
            var diff = a[i] - b[i];
            if (diff != 0)
            {
                return diff;
            }
        }

        return a.Length - b.Length;
    }
}
