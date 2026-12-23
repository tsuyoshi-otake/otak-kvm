using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Bridge;
using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Transport.Legacy.Clipboard;

/// <summary>
/// Stateful assembler that accumulates
/// <see cref="LegacyPackageType.ClipboardText"/> or
/// <see cref="LegacyPackageType.ClipboardImage"/> chunks arriving over a
/// legacy peer connection and emits a single <see cref="ClipboardTextEvent"/>
/// or <see cref="ClipboardImageEvent"/> when the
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
    private LegacyPackageType? _inProgress;
    private bool _overflow;
    private LegacyDATA _first;
    private int _lastId;
    private int _chunks;
    private int _idGaps;
    private int _foreignSrcChunks;

    /// <summary>
    /// Feed a packet into the assembler. If the packet completes a clipboard
    /// transfer, return the assembled event; otherwise return
    /// <see langword="null"/>. A terminator that closes a dropped transfer
    /// also returns <see langword="null"/> and sets <see cref="LastDrop"/>.
    /// </summary>
    public InputEvent? TryConsume(in LegacyDATA packet, long timestampUnixNs)
    {
        switch (packet.Type)
        {
            case LegacyPackageType.ClipboardText or LegacyPackageType.ClipboardImage:
                AddChunk(packet);
                return null;

            // A stray terminator without any preceding chunk is ignored.
            case LegacyPackageType.ClipboardDataEnd when _inProgress is { } type:
                var done = Complete(type, packet.Id, timestampUnixNs, out var failure);
                LastDrop = done is null
                    ? new LegacyClipboardDrop(
                        type == LegacyPackageType.ClipboardImage ? LegacyClipboardKind.Image : LegacyClipboardKind.Text,
                        _buffer.Length, _chunks, failure, _first.Src, _first.Id, _idGaps, _foreignSrcChunks)
                    : null;
                Reset();
                return done;

            default:
                return null;
        }
    }

    /// <summary>
    /// True when packets have been consumed but no terminator has arrived
    /// yet. Useful for diagnostics / dropped-tail detection on peer loss.
    /// </summary>
    internal bool HasPartial => _inProgress is not null;

    /// <summary>
    /// Buffered payload size of the transfer the last terminator closed, when
    /// that transfer was dropped (over the inline limit or undecodable); 0
    /// when it was delivered.
    /// </summary>
    internal long LastDroppedBytes => LastDrop?.Bytes ?? 0;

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
        _inProgress = null;
        _overflow = false;
        _chunks = 0;
        _idGaps = 0;
        _foreignSrcChunks = 0;
        _buffer.SetLength(0);
    }

    private void AddChunk(in LegacyDATA packet)
    {
        // A chunk of the other kind starts a new transfer: the one before it
        // was cut off without its terminator.
        if (_inProgress != packet.Type)
        {
            Reset();
            _inProgress = packet.Type;
            _first = packet;
        }
        else
        {
            if (packet.Id != unchecked(_lastId + 1))
            {
                _idGaps++;
            }

            if (packet.Src != _first.Src)
            {
                _foreignSrcChunks++;
            }
        }

        _lastId = packet.Id;
        _chunks++;

        // MWB never sends more than its inline limit this way; past it
        // the transfer is dropped instead of buffering without bound.
        if (_overflow || _buffer.Length >= LegacyClipboardFraming.MaxInlineBytes)
        {
            _overflow = true;
            return;
        }

        Span<byte> chunk = stackalloc byte[LegacyDATA.ClipboardChunkSize];
        packet.ReadClipboardChunk(chunk);
        _buffer.Write(chunk);
    }

    private InputEvent? Complete(
        LegacyPackageType type, int terminatorId, long timestampUnixNs, out MwbClipboardDecodeFailure failure)
    {
        if (_overflow)
        {
            failure = MwbClipboardDecodeFailure.TooLarge;
            return null;
        }

        var origin = new MachineId(_first.Src);
        var target = _first.Des == (uint)LegacyIdReserved.All ? MachineId.None : new MachineId(_first.Des);
        if (type == LegacyPackageType.ClipboardImage)
        {
            return LegacyClipboardImage.TryCreate(
                _buffer.ToArray(), origin, target, timestampUnixNs, terminatorId, out failure);
        }

        return MwbClipboardTextCodec.Decode(_buffer.GetBuffer().AsSpan(0, (int)_buffer.Length), out failure) is { } text
            ? new ClipboardTextEvent
            {
                Origin = origin,
                Target = target,
                TimestampUnixNs = timestampUnixNs,
                Sequence = terminatorId,
                Text = text,
            }
            : null;
    }
}

/// <summary>
/// Why and how an inbound clipboard transfer was dropped, from packet
/// headers only (never the content).
/// </summary>
/// <param name="Kind">Text or Image.</param>
/// <param name="Bytes">Buffered payload size.</param>
/// <param name="Chunks">Content packets in the transfer.</param>
/// <param name="Failure">Decode result (TooLarge when over the inline limit).</param>
/// <param name="FirstSrc">Src of the first chunk; MWB stamps its machine id.</param>
/// <param name="FirstPacketId">Packet Id of the first chunk.</param>
/// <param name="IdGaps">Chunks whose Id did not follow the previous chunk's.</param>
/// <param name="ForeignSrcChunks">Chunks whose Src differed from the first chunk's.</param>
public sealed record LegacyClipboardDrop(
    LegacyClipboardKind Kind,
    long Bytes,
    int Chunks,
    MwbClipboardDecodeFailure Failure,
    uint FirstSrc,
    int FirstPacketId,
    int IdGaps,
    int ForeignSrcChunks);
