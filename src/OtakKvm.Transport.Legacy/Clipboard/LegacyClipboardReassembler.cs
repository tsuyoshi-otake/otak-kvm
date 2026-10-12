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
    private bool _overflow;
    private uint _firstSrc;
    private int _firstId;
    private int _lastId;
    private int _chunks;
    private int _idGaps;
    private int _foreignSrcChunks;

    /// <summary>
    /// Feed a packet into the assembler. If the packet completes a clipboard
    /// transfer, return the assembled <see cref="ClipboardTextEvent"/>;
    /// otherwise return <see langword="null"/>. A terminator that closes a
    /// dropped transfer also returns <see langword="null"/> and sets
    /// <see cref="LastDroppedBytes"/>.
    /// </summary>
    public ClipboardTextEvent? TryConsume(in LegacyDATA packet, long timestampUnixNs)
    {
        switch (packet.Type)
        {
            case LegacyPackageType.ClipboardText:
                if (!_inProgress)
                {
                    _origin = new MachineId(packet.Src);
                    _target = packet.Des == (uint)LegacyIdReserved.All
                        ? MachineId.None
                        : new MachineId(packet.Des);
                    _inProgress = true;
                    _buffer.SetLength(0);
                    _firstSrc = packet.Src;
                    _firstId = packet.Id;
                }
                else
                {
                    if (packet.Id != unchecked(_lastId + 1))
                    {
                        _idGaps++;
                    }

                    if (packet.Src != _firstSrc)
                    {
                        _foreignSrcChunks++;
                    }
                }

                _lastId = packet.Id;
                _chunks++;

                // MWB never sends more than its inline limit this way; past it
                // the transfer is dropped instead of buffering without bound.
                if (_overflow || _buffer.Length >= MwbClipboardTextCodec.MaxInlineCompressedBytes)
                {
                    _overflow = true;
                    return null;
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

                var size = _buffer.Length;
                var failure = MwbClipboardDecodeFailure.TooLarge;
                var text = _overflow
                    ? null
                    : MwbClipboardTextCodec.Decode(_buffer.GetBuffer().AsSpan(0, (int)size), out failure);
                var drop = text is null
                    ? new LegacyClipboardDrop(size, _chunks, failure, _firstSrc, _firstId, _idGaps, _foreignSrcChunks)
                    : null;
                var origin = _origin;
                var target = _target;
                Reset();
                LastDrop = drop;

                if (text is null)
                {
                    return null;
                }

                return new ClipboardTextEvent
                {
                    Origin = origin,
                    Target = target,
                    TimestampUnixNs = timestampUnixNs,
                    Text = text,
                };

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
    /// Buffered payload size of the transfer the last terminator closed, when
    /// that transfer was dropped (over the inline limit or undecodable); 0
    /// when it was delivered. Lets the caller log a drop by size without
    /// seeing the content.
    /// </summary>
    public long LastDroppedBytes => LastDrop?.Bytes ?? 0;

    /// <summary>
    /// Packet-level facts about the transfer the last terminator closed, when
    /// it was dropped; null when it was delivered. Headers only, no content.
    /// </summary>
    public LegacyClipboardDrop? LastDrop { get; private set; }

    /// <summary>
    /// Drop any in-flight state (e.g. on peer disconnect mid-transfer).
    /// </summary>
    public void Reset()
    {
        _inProgress = false;
        _overflow = false;
        _chunks = 0;
        _idGaps = 0;
        _foreignSrcChunks = 0;
        _buffer.SetLength(0);
        _origin = MachineId.None;
        _target = MachineId.None;
    }
}

/// <summary>
/// Why and how an inbound clipboard transfer was dropped, from packet
/// headers only (never the content).
/// </summary>
/// <param name="Bytes">Buffered payload size.</param>
/// <param name="Chunks">ClipboardText packets in the transfer.</param>
/// <param name="Failure">Decode result (TooLarge when over the inline limit).</param>
/// <param name="FirstSrc">Src of the first chunk; MWB stamps its machine id.</param>
/// <param name="FirstPacketId">Packet Id of the first chunk.</param>
/// <param name="IdGaps">Chunks whose Id did not follow the previous chunk's.</param>
/// <param name="ForeignSrcChunks">Chunks whose Src differed from the first chunk's.</param>
public sealed record LegacyClipboardDrop(
    long Bytes,
    int Chunks,
    MwbClipboardDecodeFailure Failure,
    uint FirstSrc,
    int FirstPacketId,
    int IdGaps,
    int ForeignSrcChunks);
