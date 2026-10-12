using System.Buffers;
using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Transport.Legacy.Wire;

/// <summary>
/// Outcome of a <see cref="LegacyFrameReader.ReadAsync"/> call.
/// </summary>
public enum FrameReadOutcome
{
    /// <summary>Packet read and validated successfully.</summary>
    Valid,

    /// <summary>Magic number mismatched; likely wrong security code or desync.</summary>
    InvalidMagic,

    /// <summary>Checksum mismatched; rare under intact AES decryption — usually desync.</summary>
    InvalidChecksum,

    /// <summary>Stream ended cleanly (EOF) before any data arrived.</summary>
    EndOfStream,

    /// <summary>Short read — the stream gave us fewer than 32 bytes before EOF.</summary>
    TruncatedFrame,
}

public readonly record struct FrameReadResult(FrameReadOutcome Outcome, LegacyDATA Packet);

/// <summary>
/// Deserializes <see cref="LegacyDATA"/> packets from the wire. Handles the
/// two-read shape of MWB packets: 32 bytes minimum, with an additional 32
/// bytes if <see cref="LegacyDATA.IsBigPackage"/> is true for the packet
/// type. Mirrors <c>SocketStuff.TcpReceiveData</c>
/// (<c>SocketStuff.cs:558-610</c>).
/// </summary>
/// <remarks>
/// Not thread-safe. Each direction of a connection needs its own reader.
/// The underlying stream is typically a <see cref="System.Security.Cryptography.CryptoStream"/>
/// wrapping the TCP NetworkStream.
/// </remarks>
public sealed class LegacyFrameReader
{
    private readonly Stream _stream;
    private readonly uint _magicNumber;

    public LegacyFrameReader(Stream stream, uint magicNumber)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        _magicNumber = magicNumber;
    }

    public async ValueTask<FrameReadResult> ReadAsync(CancellationToken ct = default)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(LegacyDATA.BigSize);
        try
        {
            var head = buffer.AsMemory(0, LegacyDATA.SmallSize);
            int bytesRead;
            try
            {
                bytesRead = await ReadAtLeastAsync(head, LegacyDATA.SmallSize, ct).ConfigureAwait(false);
            }
            catch (EndOfStreamException)
            {
                return new FrameReadResult(FrameReadOutcome.EndOfStream, default);
            }

            if (bytesRead == 0)
            {
                return new FrameReadResult(FrameReadOutcome.EndOfStream, default);
            }

            if (bytesRead < LegacyDATA.SmallSize)
            {
                return new FrameReadResult(FrameReadOutcome.TruncatedFrame, default);
            }

            var headSpan = head.Span;
            if (!PackageHeader.Validate(headSpan, _magicNumber))
            {
                // Distinguish magic vs checksum by re-running the magic check alone.
                var observedMagic = (headSpan[3] << 24) | (headSpan[2] << 16);
                var outcome = observedMagic != (int)(_magicNumber & 0xFFFF0000u)
                    ? FrameReadOutcome.InvalidMagic
                    : FrameReadOutcome.InvalidChecksum;

                // MWB marks a bad head as Invalid (0xFF), which has the Matrix
                // bit and so counts as big: it always consumes 32 more bytes.
                // Do the same so both ends skip the same amount. A short tail
                // surfaces as end of stream on the next read.
                try
                {
                    await ReadAtLeastAsync(buffer.AsMemory(LegacyDATA.SmallSize, LegacyDATA.SmallSize), LegacyDATA.SmallSize, ct)
                        .ConfigureAwait(false);
                }
                catch (EndOfStreamException)
                {
                }

                return new FrameReadResult(outcome, default);
            }

            PackageHeader.Erase(headSpan);

            var type = (LegacyPackageType)headSpan[0];
            if (type.IsBigPackage())
            {
                var tail = buffer.AsMemory(LegacyDATA.SmallSize, LegacyDATA.SmallSize);
                try
                {
                    var tailRead = await ReadAtLeastAsync(tail, LegacyDATA.SmallSize, ct).ConfigureAwait(false);
                    if (tailRead < LegacyDATA.SmallSize)
                    {
                        return new FrameReadResult(FrameReadOutcome.TruncatedFrame, default);
                    }
                }
                catch (EndOfStreamException)
                {
                    return new FrameReadResult(FrameReadOutcome.TruncatedFrame, default);
                }
            }
            else
            {
                // Zero the tail so FromBytes sees a clean 64-byte buffer.
                buffer.AsSpan(LegacyDATA.SmallSize, LegacyDATA.SmallSize).Clear();
            }

            var packet = LegacyDATA.FromBytes(buffer.AsSpan(0, LegacyDATA.BigSize));
            return new FrameReadResult(FrameReadOutcome.Valid, packet);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async ValueTask<int> ReadAtLeastAsync(Memory<byte> destination, int minimumBytes, CancellationToken ct)
    {
        var total = 0;
        while (total < minimumBytes)
        {
            var read = await _stream.ReadAsync(destination[total..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                return total;
            }

            total += read;
        }

        return total;
    }
}
