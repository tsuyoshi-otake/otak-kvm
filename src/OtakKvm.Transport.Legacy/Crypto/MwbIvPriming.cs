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
    /// Write and flush this side's priming block. Sent during stream setup,
    /// while the peer's block is read later, on the first read (see
    /// <see cref="MwbSecureStreams"/>), so setup never waits for the peer.
    /// </summary>
    public static async Task SendAsync(Stream encryptStream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(encryptStream);

        var send = RandomNumberGenerator.GetBytes(BlockSize);
        await encryptStream.WriteAsync(send, ct).ConfigureAwait(false);
        await encryptStream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Read and discard the peer's priming block.</summary>
    public static async Task ReceiveAsync(Stream decryptStream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(decryptStream);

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
