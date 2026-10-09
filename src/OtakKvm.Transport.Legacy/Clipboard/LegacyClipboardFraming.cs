using System.Buffers;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Bridge;
using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Transport.Legacy.Clipboard;

/// <summary>
/// Helpers that serialize a clipboard text payload as a sequence of MWB
/// big-packets (<see cref="LegacyPackageType.ClipboardText"/> chunks +
/// terminating <see cref="LegacyPackageType.ClipboardDataEnd"/>), and
/// reassemble the reverse direction. Mirrors <c>Core/Clipboard.cs:253-373</c>.
/// </summary>
/// <remarks>
/// <para>
/// MWB's "small data" clipboard path streams these packets on the
/// <b>control</b> TCP connection (port 15101) — no separate clipboard port
/// hand-shake is needed for payloads up to
/// <see cref="MwbClipboardTextCodec.MaxInlineCompressedBytes"/>. See
/// <c>Core/Receiver.cs:361-379</c>.
/// </para>
/// <para>
/// The chunked payload is <see cref="MwbClipboardTextCodec"/>'s Deflate
/// stream. The final chunk is zero-padded to
/// <see cref="LegacyDATA.ClipboardChunkSize"/>; the Deflate end-of-stream
/// marker makes the padding harmless.
/// </para>
/// </remarks>
public static class LegacyClipboardFraming
{
    /// <summary>
    /// Encode <paramref name="text"/> into a sequence of
    /// <see cref="LegacyPackageType.ClipboardText"/> packets followed by
    /// a single <see cref="LegacyPackageType.ClipboardDataEnd"/> terminator.
    /// </summary>
    /// <param name="text">Clipboard text (any length, including empty).</param>
    /// <param name="selfId">MachineId to stamp on the <c>Src</c> field.</param>
    /// <param name="target">Recipient; <see cref="MachineId.None"/> for broadcast.</param>
    /// <param name="nextPacketId">Callback that returns a fresh monotonic
    /// packet id per packet.</param>
    /// <returns>
    /// Packets in wire order, or an empty list when the compressed text
    /// exceeds <see cref="MwbClipboardTextCodec.MaxInlineCompressedBytes"/>
    /// (MWB's pull path for large data is not implemented).
    /// </returns>
    public static IReadOnlyList<LegacyDATA> Encode(
        string text,
        MachineId selfId,
        MachineId target,
        Func<int> nextPacketId)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(nextPacketId);

        var bytes = MwbClipboardTextCodec.Encode(text);
        if (bytes.Length > MwbClipboardTextCodec.MaxInlineCompressedBytes)
        {
            return [];
        }

        var chunkCount = (bytes.Length + LegacyDATA.ClipboardChunkSize - 1) / LegacyDATA.ClipboardChunkSize;
        var packets = new List<LegacyDATA>(chunkCount + 1);
        var des = target == MachineId.None ? (uint)LegacyIdReserved.All : target.Value;

        Span<byte> chunk = stackalloc byte[LegacyDATA.ClipboardChunkSize];
        for (var offset = 0; offset < bytes.Length; offset += LegacyDATA.ClipboardChunkSize)
        {
            var len = Math.Min(LegacyDATA.ClipboardChunkSize, bytes.Length - offset);
            chunk.Clear();
            bytes.AsSpan(offset, len).CopyTo(chunk);

            var packet = new LegacyDATA
            {
                Type = LegacyPackageType.ClipboardText,
                Id = nextPacketId(),
                Src = selfId.Value,
                Des = des,
            };
            packet.WriteClipboardChunk(chunk);
            packets.Add(packet);
        }

        packets.Add(new LegacyDATA
        {
            Type = LegacyPackageType.ClipboardDataEnd,
            Id = nextPacketId(),
            Src = selfId.Value,
            Des = des,
        });

        return packets;
    }

    /// <summary>
    /// Decode a previously encoded payload. <paramref name="packets"/> must
    /// contain the <see cref="LegacyPackageType.ClipboardText"/> chunks in
    /// order, optionally terminated by a
    /// <see cref="LegacyPackageType.ClipboardDataEnd"/>. The terminator is
    /// ignored if present; decoding always uses every non-terminator chunk.
    /// Returns <see langword="null"/> when the payload does not decode
    /// (see <see cref="MwbClipboardTextCodec.Decode"/>).
    /// </summary>
    public static string? Decode(IEnumerable<LegacyDATA> packets)
    {
        ArgumentNullException.ThrowIfNull(packets);

        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(LegacyDATA.ClipboardChunkSize);
        try
        {
            foreach (var packet in packets)
            {
                if (packet.Type == LegacyPackageType.ClipboardDataEnd)
                {
                    break;
                }

                if (packet.Type != LegacyPackageType.ClipboardText)
                {
                    continue;
                }

                packet.ReadClipboardChunk(chunk.AsSpan(0, LegacyDATA.ClipboardChunkSize));
                buffer.Write(chunk, 0, LegacyDATA.ClipboardChunkSize);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        return MwbClipboardTextCodec.Decode(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }
}
