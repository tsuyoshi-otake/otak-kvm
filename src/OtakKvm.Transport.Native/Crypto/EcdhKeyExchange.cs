using System.Security.Cryptography;

namespace OtakKvm.Transport.Native.Crypto;

/// <summary>
/// ECDH key-agreement helper used during pairing. Keeps the crypto behind
/// one small surface so the pairing flow code can stay focused on the
/// handshake logic.
/// </summary>
/// <remarks>
/// <para>
/// The design document calls for X25519, but .NET 10 does not yet ship
/// first-class X25519 across all platforms — Windows Cryptography Next
/// Generation (CNG) only exposes X25519 on Windows 10 1903+ and the
/// managed APIs remain P-series. For MVP we use ECDH P-256, which
/// provides equivalent 128-bit security and is uniformly supported. The
/// on-wire format is intentionally opaque (<see cref="ExportPublicKey"/>
/// returns a raw byte blob) so we can migrate to X25519 later without
/// breaking the pairing protocol — only the wire fingerprint length
/// changes.
/// </para>
/// </remarks>
public sealed class EcdhKeyExchange : IDisposable
{
    private readonly ECDiffieHellman _ecdh;

    private EcdhKeyExchange(ECDiffieHellman ecdh)
    {
        _ecdh = ecdh;
    }

    /// <summary>
    /// Generate a fresh ephemeral keypair on NIST P-256.
    /// </summary>
    public static EcdhKeyExchange Generate() =>
        new(ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256));

    /// <summary>
    /// Export the public key as SubjectPublicKeyInfo DER bytes — the
    /// canonical interoperable encoding used in peers.json and in the
    /// PIN verification MAC.
    /// </summary>
    public byte[] ExportPublicKey() => _ecdh.ExportSubjectPublicKeyInfo();

    /// <summary>
    /// Derive the shared secret with the peer's public key (same
    /// SubjectPublicKeyInfo DER encoding that <see cref="ExportPublicKey"/>
    /// produces). Returns 32 bytes (P-256 shared secret size via SHA-256
    /// KDF).
    /// </summary>
    public byte[] DeriveSharedSecret(byte[] peerPublicKey)
    {
        ArgumentNullException.ThrowIfNull(peerPublicKey);
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerPublicKey, out _);
        return _ecdh.DeriveKeyFromHash(peer.PublicKey, HashAlgorithmName.SHA256);
    }

    public void Dispose() => _ecdh.Dispose();
}
