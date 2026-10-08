using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace OtakKvm.Transport.Legacy.Crypto;

/// <summary>
/// Computes the 32-bit "magic number" MWB uses as a lightweight integrity
/// check in every packet header. Matches <c>Encryption.Get24BitHash</c>
/// (<c>Core/Encryption.cs:170-197</c>).
/// </summary>
/// <remarks>
/// <para>
/// Only the upper 16 bits of this value make it onto the wire (bytes 2-3 of
/// each packet header), but the full 32-bit value is computed here for
/// diagnostic logging and so that test vectors can lock the exact MWB
/// algorithm, including the <c>&lt;&lt;23</c> quirk noted below.
/// </para>
/// <para>
/// Algorithm (do not "simplify"):
/// 1. Take the security code. Low-byte cast each char into a 32-byte buffer,
///    zero-padded beyond the code's length (<c>bytes[i] = (byte)st[i]</c> in
///    MWB, which for ASCII inputs is equivalent to ASCII encoding).
/// 2. SHA-512 it. Then SHA-512 the output 50,000 more times.
/// 3. Pack into uint: <c>(h[0] &lt;&lt; 23) + (h[1] &lt;&lt; 16) + (h[63] &lt;&lt; 8) + h[2]</c>.
///    Note the <c>&lt;&lt;23</c> (not &lt;&lt;24) — this matches MWB exactly.
///    Because bit 23 is shared by <c>h[0]</c> and <c>h[1]</c>, the terms
///    must be <em>added</em> (MWB and PowerToys both use <c>+</c>); a
///    bitwise OR drops the carry into bit 24 for about a quarter of all
///    security codes and then no frame of that peer validates.
/// </para>
/// </remarks>
public static class MwbMagicNumber
{
    public const int PaddedSize = 32;   // Package.PACKAGE_SIZE
    private const int Iterations = 50_000;

    // Pure function of (code, hash family); inbound scheme detection tries
    // several families per connection, so compute each one once.
    private static readonly ConcurrentDictionary<(string Code, bool Sha256), uint> Cache = new();

    /// <summary>
    /// Compute the magic number for a given security code. Same security
    /// code → same magic, deterministically.
    /// </summary>
    /// <param name="compat">
    /// Garage MWB 2.2.1 uses SHA-256 for the hash chain; every PowerToys
    /// generation (fixed-salt and salted) uses SHA-512. Must match the peer
    /// you are talking to.
    /// </param>
    public static uint Compute(string securityCode, MwbCompat compat = MwbCompat.Garage)
    {
        ArgumentException.ThrowIfNullOrEmpty(securityCode);
        return Cache.GetOrAdd(
            (securityCode, compat == MwbCompat.Garage),
            static k => ComputeUncached(k.Code, k.Sha256));
    }

    private static uint ComputeUncached(string securityCode, bool sha256)
    {

        Span<byte> buffer = stackalloc byte[PaddedSize];
        var len = Math.Min(securityCode.Length, PaddedSize);
        for (var i = 0; i < len; i++)
        {
            // Low-byte cast; matches MWB's `bytes[i] = (byte)st[i]`.
            buffer[i] = (byte)securityCode[i];
        }

        var hashSize = sha256
            ? SHA256.HashSizeInBytes
            : SHA512.HashSizeInBytes;
        Span<byte> hash = stackalloc byte[hashSize];

        if (sha256)
        {
            SHA256.HashData(buffer, hash);
            for (var i = 0; i < Iterations; i++)
            {
                SHA256.HashData(hash, hash);
            }
        }
        else
        {
            SHA512.HashData(buffer, hash);
            for (var i = 0; i < Iterations; i++)
            {
                SHA512.HashData(hash, hash);
            }
        }

        // Intentional <<23 (not <<24) and '+' (not '|') — MWB quirks, must
        // replicate: the h[0] and h[1] terms overlap at bit 23 and carry.
        return ((uint)hash[0] << 23)
             + ((uint)hash[1] << 16)
             + ((uint)hash[^1] << 8)
             + (uint)hash[2];
    }
}
