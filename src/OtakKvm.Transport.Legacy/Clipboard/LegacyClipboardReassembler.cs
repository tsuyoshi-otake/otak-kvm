using System.Buffers;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Bridge;
using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Transport.Legacy.Clipboard;

/// <summary>
/// Stateful assembler that accumulates
/// <see cref="LegacyPackageType.ClipboardText"/> chunks arriving over a
/// legacy peer connection and emits a single
/// <see cref="ClipboardTextEvent"/> when the
/// <see cref="LegacyPackageType.ClipboardDataEnd"/> terminator is seen.
/// Other packet types are ignored so the caller can keep piping them to the
/// main <c>Incoming</c> channel without interrupting the assembler.
/// </summary>
/// <remarks>
/// Not thread-safe. One assembler per peer connection; callers must not
/// hand the same instance to multiple readers.
/// </remarks>
public sealed class LegacyClipboardReassembler
{
    private readonly MemoryStream _buffer = new();
    private MachineId _origin = MachineId.None;
    private MachineId _target = MachineId.None;
    private bool _inProgress;

    /// <summary>
    /// Feed a packet into the assembler. If the packet completes a clipboard
    /// transfer, return the assembled <see cref="ClipboardTextEvent"/>;
    /// otherwise return <see langword="null"/>.
    /// </summary>
    public ClipboardTextEvent? TryConsume(in LegacyDATA packet, long timestampUnixNs)
    {
        switch (packet.Type)
        {
            case LegacyPackageType.ClipboardText:
                var origin = new MachineId(packet.Src);
                var target = packet.Des == (uint)LegacyIdReserved.All
                    ? MachineId.None
                    : new MachineId(packet.Des);

                if (!_inProgress)
                {
                    _origin = origin;
                    _target = target;
                    _inProgress = true;
                    _buffer.SetLength(0);
                }

                Span<byte> chunk = stackalloc byte[LegacyDATA.ClipboardChunkSize];
                packet.ReadClipboardChunk(chunk);
                _buffer.Write(chunk);
                return null;

            case LegacyPackageType.ClipboardDataEnd:
                if (!_inProgress)
                {
                    // Stray terminator without any preceding text chunk; ignore.
                    return null;
                }

                var text = LegacyClipboardFraming.DecodeUtf16Trimmed(
                    _buffer.GetBuffer().AsSpan(0, (int)_buffer.Length));

                var evt = new ClipboardTextEvent
                {
                    Origin = _origin,
                    Target = _target,
                    TimestampUnixNs = timestampUnixNs,
                    Text = text,
                };

                _inProgress = false;
                _buffer.SetLength(0);
                _origin = MachineId.None;
                _target = MachineId.None;
                return evt;

            default:
                return null;
        }
    }

    /// <summary>
    /// True when packets have been consumed but no terminator has arrived
    /// yet. Useful for diagnostics / dropped-tail detection on peer loss.
    /// </summary>
    public bool HasPartial => _inProgress;

    /// <summary>
    /// Drop any in-flight state (e.g. on peer disconnect mid-transfer).
    /// </summary>
    public void Reset()
    {
        _inProgress = false;
        _buffer.SetLength(0);
        _origin = MachineId.None;
        _target = MachineId.None;
    }
}
