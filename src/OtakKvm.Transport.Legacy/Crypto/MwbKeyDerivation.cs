using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace OtakKvm.Transport.Legacy.Crypto;

/// <summary>
/// Which Mouse-Without-Borders encryption generation the far end speaks.
/// Packet layout and magic-number packing are shared by all four. The first
/// three encrypt with AES-CBC behind a random priming block and differ in the
/// key derivation, the IV and (for <see cref="PowerToysSalted"/>) a cleartext
/// stream header; <see cref="PowerToysAuthenticated"/> replaces all of that
/// and the control handshake.
/// </summary>
/// <remarks>
/// Values are appended only — profiles persist the name, but the numeric
/// order is kept stable as well.
/// </remarks>
public enum MwbCompat
{
    /// <summary>
    /// Standalone "Microsoft Garage" MWB up to and including 2.2.1.x.
    /// Uses <see cref="HashAlgorithmName.SHA1"/> (the 3-arg
    /// <c>Rfc2898DeriveBytes(string, byte[], int)</c> ctor default).
    /// </summary>
    Garage,

    /// <summary>
    /// PowerToys' Mouse Without Borders module, v0.64 through v0.100.
    /// Same fixed salt / IV as Garage, PBKDF2 upgraded to
    /// <see cref="HashAlgorithmName.SHA512"/>.
    /// </summary>
    PowerToys,

    /// <summary>
    /// PowerToys' Mouse Without Borders module, v0.101 and v0.102
    /// (PowerToys #48742 / #49600). Each direction of every TCP stream
    /// starts with a <see cref="MwbKeyDerivation.SaltedHeaderSize"/>-byte
    /// cleartext header — a random salt, then a random IV — and that
    /// direction's key is PBKDF2-SHA512(code, salt, 100,000). See
    /// <see cref="MwbSecureStreams"/>.
    /// </summary>
    PowerToysSalted,

    /// <summary>
    /// PowerToys' Mouse Without Borders module, v0.103 (0.103.3551) and later
    /// (PowerToys #52944), which accepts no older scheme. Both sides
    /// contribute to the connection's keys and AES-256-GCM authenticates every
    /// record. See <see cref="MwbAuthenticatedStream"/>.
    /// </summary>
    PowerToysAuthenticated,
}

/// <summary>
/// Derives the AES-256 key and CBC IV from a user security code, matching
/// MWB's <c>Encryption.GenLegalKey</c> / <c>GenLegalIV</c>.
/// </summary>
/// <remarks>
/// Both ends of an MWB connection derive the same key/IV from the same
/// security code. MWB caches the result per-code; we follow suit (PBKDF2
/// with 50,000 iterations is ~50 ms on a modern CPU and shouldn't block
/// every connect).
/// <para>
/// Salt is the fixed ASCII string "18446744073709551615" (the decimal form
/// of <c>ulong.MaxValue</c>), IV is its first 16 ASCII bytes. Never change
/// these — they are part of the wire contract.
/// </para>
/// </remarks>
public static class MwbKeyDerivation
{
    /// <summary>
    /// <c>ulong.MaxValue.ToString(CultureInfo.InvariantCulture)</c> — 20 ASCII bytes.
    /// Used both as the PBKDF2 salt and as the source of the AES IV.
    /// </summary>
    public const string InitialIV = "18446744073709551615";

    public const int AesKeySize = 32;          // 256 bits
    public const int AesIvSize = 16;           // AES block size

    /// <summary>Random salt length in a <see cref="MwbCompat.PowerToysSalted"/> stream header.</summary>
    public const int SaltSize = 16;

    /// <summary>
    /// Cleartext header each <see cref="MwbCompat.PowerToysSalted"/> writer
    /// sends before any ciphertext: salt (<see cref="SaltSize"/>) then IV
    /// (<see cref="AesIvSize"/>). PowerToys <c>Encryption.GetEncryptedStream</c>.
    /// </summary>
    public const int SaltedHeaderSize = SaltSize + AesIvSize;

    private const int PbkdfIterations = 50_000;

    /// <summary>PowerToys <c>Encryption.KeyDerivationIterations</c> (v0.101 and v0.102).</summary>
    private const int SaltedPbkdfIterations = 100_000;

    // The fixed-salt keys are a pure function of (code, compat); MWB caches
    // them per code too. Inbound scheme detection would otherwise pay two
    // 50,000-round PBKDF2 runs on every connection.
    private static readonly ConcurrentDictionary<(string Code, MwbCompat Compat), byte[]> FixedKeyCache = new();

    /// <summary>
    /// Derive the 32-byte AES-256 key of a fixed-salt scheme
    /// (<see cref="MwbCompat.Garage"/> or <see cref="MwbCompat.PowerToys"/>)
    /// from the user's security code. Returns a fresh copy each call.
    /// </summary>
    /// <param name="securityCode">Shared secret typed into MWB and otak-kvm.</param>
    /// <param name="compat">Which MWB variant the peer speaks. Garage (2.2.1)
    /// uses SHA-1, PowerToys up to 0.100 uses SHA-512.
    /// <see cref="MwbCompat.PowerToysSalted"/> has no fixed key — use
    /// <see cref="DeriveSaltedKey"/> with the stream header's salt.</param>
    public static byte[] DeriveKey(string securityCode, MwbCompat compat = MwbCompat.Garage)
    {
        ArgumentException.ThrowIfNullOrEmpty(securityCode);
        if (compat == MwbCompat.PowerToysSalted)
        {
            throw new ArgumentException(
                "PowerToysSalted derives a key per stream; use DeriveSaltedKey with the header salt.",
                nameof(compat));
        }

        if (compat is not (MwbCompat.Garage or MwbCompat.PowerToys))
        {
            throw new ArgumentOutOfRangeException(nameof(compat));
        }

        var key = FixedKeyCache.GetOrAdd((securityCode, compat), static k =>
        {
            // MWB uses ASCIIEncoding.Unicode.GetBytes, which is UTF-16LE.
            byte[] salt = Encoding.Unicode.GetBytes(InitialIV);
            var hash = k.Compat == MwbCompat.Garage
                ? HashAlgorithmName.SHA1
                : HashAlgorithmName.SHA512;
            return Rfc2898DeriveBytes.Pbkdf2(
                password: k.Code,
                salt: salt,
                iterations: PbkdfIterations,
                hashAlgorithm: hash,
                outputLength: AesKeySize);
        });
        return (byte[])key.Clone();
    }

    /// <summary>
    /// Derive the AES-256 key of one <see cref="MwbCompat.PowerToysSalted"/>
    /// stream direction from the security code and the salt carried in that
    /// direction's header. Matches PowerToys <c>Encryption.GenLegalKey</c>:
    /// PBKDF2 over the UTF-8 code, SHA-512, 100,000 iterations.
    /// </summary>
    public static byte[] DeriveSaltedKey(string securityCode, ReadOnlySpan<byte> salt)
    {
        ArgumentException.ThrowIfNullOrEmpty(securityCode);
        if (salt.Length != SaltSize)
        {
            throw new ArgumentException($"Salt must be {SaltSize} bytes.", nameof(salt));
        }

        return Rfc2898DeriveBytes.Pbkdf2(
            securityCode.AsSpan(),
            salt,
            SaltedPbkdfIterations,
            HashAlgorithmName.SHA512,
            AesKeySize);
    }

    /// <summary>
    /// Derive the 16-byte AES IV of the fixed-salt schemes. Uses the first
    /// 16 ASCII bytes of <see cref="InitialIV"/>. Same for Garage and
    /// PowerToys up to 0.100; <see cref="MwbCompat.PowerToysSalted"/> sends
    /// its IV in the stream header instead.
    /// </summary>
    public static byte[] DeriveIV()
    {
        Span<byte> buffer = stackalloc byte[AesIvSize];
        buffer.Fill((byte)' ');
        var src = InitialIV.AsSpan(0, Math.Min(InitialIV.Length, AesIvSize));
        Encoding.ASCII.GetBytes(src, buffer);
        return buffer.ToArray();
    }
}
