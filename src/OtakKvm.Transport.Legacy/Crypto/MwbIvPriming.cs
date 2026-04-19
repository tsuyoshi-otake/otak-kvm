using System.Security.Cryptography;

namespace OtakKvm.Transport.Legacy.Crypto;

/// <summary>
/// Exchanges one AES block (16 bytes) of random data in each direction
/// immediately after the CryptoStreams are wrapped, so the CBC chain moves
/// past the deterministic <see cref="MwbKeyDerivation.InitialIV"/> before
/// any packet data is sent. Wire-compatible with MWB's
/// <c>Common.SendOrReceiveARandomDataBlockPerInitialIV</c>
/// (<c>Core/Common.cs:1528</c>) which both sides call during
/// <c>TcpSk.EncryptedStream</c> / <c>DecryptedStream</c> property access.
/// </summary>
/// <remarks>
/// Without this the first real packet decrypts to garbage because the
/// recipient's CBC block state does not match the sender's — the sender's
/// first ciphertext block XORs against <see cref="MwbKeyDerivation.InitialIV"/>
/// minus 16 bytes of entropy the other side never wrote.
/// </remarks>
public static class MwbIvPriming
{
    /// <summary>AES block size (16 bytes) — one block primes the CBC chain.</summary>
    public const int BlockSize = MwbKeyDerivation.AesIvSize;

    /// <summary>
    /// Write 16 random bytes into the encrypt stream, then read 16 bytes
    /// from the decrypt stream. Must be called on both sides before the
    /// handshake packets are exchanged.
    /// </summary>
    public static async Task PrimeAsync(
        Stream encryptStream,
        Stream decryptStream,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(encryptStream);
        ArgumentNullException.ThrowIfNull(decryptStream);

        var send = RandomNumberGenerator.GetBytes(BlockSize);
        await encryptStream.WriteAsync(send, ct).ConfigureAwait(false);
        await encryptStream.FlushAsync(ct).ConfigureAwait(false);

        var scratch = new byte[BlockSize];
        var total = 0;
        while (total < BlockSize)
        {
            var n = await decryptStream.ReadAsync(
                scratch.AsMemory(total, BlockSize - total), ct).ConfigureAwait(false);
            if (n == 0)
            {
                throw new EndOfStreamException(
                    $"Peer closed before priming block received ({total}/{BlockSize} bytes).");
            }

            total += n;
        }
    }
}
