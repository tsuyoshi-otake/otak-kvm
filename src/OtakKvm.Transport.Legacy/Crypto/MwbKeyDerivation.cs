using System.Security.Cryptography;
using System.Text;

namespace OtakKvm.Transport.Legacy.Crypto;

/// <summary>
/// Which Mouse-Without-Borders wire-protocol generation the far end speaks.
/// Affects PBKDF2 hash choice only; packet layout / magic-number / IV /
/// priming all match across both variants.
/// </summary>
public enum MwbCompat
{
    /// <summary>
    /// Standalone "Microsoft Garage" MWB up to and including 2.2.1.x.
    /// Uses <see cref="HashAlgorithmName.SHA1"/> (the 3-arg
    /// <c>Rfc2898DeriveBytes(string, byte[], int)</c> ctor default).
    /// </summary>
    Garage,

    /// <summary>
    /// PowerToys' Mouse Without Borders module (v0.64+). Upgraded to
    /// <see cref="HashAlgorithmName.SHA512"/>.
    /// </summary>
    PowerToys,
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

    private const int PbkdfIterations = 50_000;

    /// <summary>
    /// Minimum security-code length MWB accepts (<c>Encryption.IsKeyValid</c>).
    /// Shorter codes are rejected; longer codes are hashed just fine.
    /// </summary>
    public const int MinimumCodeLength = 16;

    /// <summary>
    /// Derive a 32-byte AES-256 key from the user's security code.
    /// </summary>
    /// <param name="securityCode">Shared secret typed into MWB and otak-kvm.</param>
    /// <param name="compat">Which MWB variant the peer speaks. Garage (2.2.1)
    /// uses SHA-1, PowerToys uses SHA-512.</param>
    public static byte[] DeriveKey(string securityCode, MwbCompat compat = MwbCompat.Garage)
    {
        ArgumentException.ThrowIfNullOrEmpty(securityCode);

        // MWB uses ASCIIEncoding.Unicode.GetBytes, which is UTF-16LE.
        byte[] salt = Encoding.Unicode.GetBytes(InitialIV);
        var hash = compat switch
        {
            MwbCompat.Garage => HashAlgorithmName.SHA1,
            MwbCompat.PowerToys => HashAlgorithmName.SHA512,
            _ => throw new ArgumentOutOfRangeException(nameof(compat)),
        };
        return Rfc2898DeriveBytes.Pbkdf2(
            password: securityCode,
            salt: salt,
            iterations: PbkdfIterations,
            hashAlgorithm: hash,
            outputLength: AesKeySize);
    }

    /// <summary>
    /// Derive the 16-byte AES IV. Uses the first 16 ASCII bytes of
    /// <see cref="InitialIV"/>. Same for both compat modes.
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
