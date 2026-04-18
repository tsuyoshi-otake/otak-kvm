using System.Buffers;
using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Transport.Legacy.Wire;

/// <summary>
/// Serializes <see cref="LegacyDATA"/> packets to the wire by copying the
/// struct bytes, stamping the header (magic + checksum), and writing 32 or
/// 64 bytes to the underlying stream. Mirrors MWB's
/// <c>SocketStuff.TcpSendData</c> (<c>SocketStuff.cs:497-529</c>).
/// </summary>
/// <remarks>
/// Not thread-safe. Each direction of a connection needs its own writer.
/// The underlying stream is typically a <see cref="System.Security.Cryptography.CryptoStream"/>
/// wrapping the TCP NetworkStream — see <see cref="Crypto.MwbCipher"/>.
/// </remarks>
public sealed class LegacyFrameWriter
{
    private readonly Stream _stream;
    private readonly uint _magicNumber;

    public LegacyFrameWriter(Stream stream, uint magicNumber)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        _magicNumber = magicNumber;
    }

    public async ValueTask WriteAsync(LegacyDATA packet, CancellationToken ct = default)
    {
        var size = packet.WireSize;
        var buffer = ArrayPool<byte>.Shared.Rent(LegacyDATA.BigSize);
        try
        {
            var span = buffer.AsSpan(0, size);
            span.Clear();
            packet.CopyTo(span);
            PackageHeader.Stamp(span, _magicNumber);
            await _stream.WriteAsync(buffer.AsMemory(0, size), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Flush the underlying stream. Important after bursts of writes to
    /// ensure small packets reach the peer without waiting for the Nagle-free
    /// TCP to coalesce at the next poll.
    /// </summary>
    public ValueTask FlushAsync(CancellationToken ct = default) =>
        new(_stream.FlushAsync(ct));
}
