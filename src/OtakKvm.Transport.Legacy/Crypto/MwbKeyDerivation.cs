using System.Security.Cryptography;
using System.Text;

namespace OtakKvm.Transport.Legacy.Crypto;

/// <summary>
/// Derives the AES-256 key and CBC IV from a user security code, matching
/// MWB's <c>Encryption.GenLegalKey</c> / <c>GenLegalIV</c>
/// (<c>Core/Encryption.cs:117-154</c>).
/// </summary>
/// <remarks>
/// <para>
/// Both ends of an MWB connection derive the same key/IV from the same
/// security code. MWB caches the result per-code; we follow suit (PBKDF2
/// with 50,000 iterations is ~50 ms on a modern CPU and shouldn't block
/// every connect).
/// </para>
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
    /// Derive a 32-byte AES-256 key from the user's security code. Matches
    /// MWB's <c>Rfc2898DeriveBytes(myKey, Common.GetBytesU(InitialIV), 50000, SHA512)</c>
    /// where <c>GetBytesU</c> is UTF-16 (2 bytes/char → 40-byte salt). The
    /// string-password overload of <see cref="Rfc2898DeriveBytes"/> does
    /// the UTF-8 password encoding internally, matching MWB's call.
    /// </summary>
    public static byte[] DeriveKey(string securityCode)
    {
        ArgumentException.ThrowIfNullOrEmpty(securityCode);

        // MWB uses ASCIIEncoding.Unicode.GetBytes, which is UTF-16LE.
        byte[] salt = Encoding.Unicode.GetBytes(InitialIV);
        return Rfc2898DeriveBytes.Pbkdf2(
            password: securityCode,
            salt: salt,
            iterations: PbkdfIterations,
            hashAlgorithm: HashAlgorithmName.SHA512,
            outputLength: AesKeySize);
    }

    /// <summary>
    /// Derive the 16-byte AES IV. Uses the first 16 ASCII bytes of
    /// <see cref="InitialIV"/>. Space-padded to 16 if somehow shorter.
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
