using System.Buffers;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Bridge;
using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Transport.Legacy.Clipboard;

/// <summary>
/// Helpers that serialize clipboard content as a sequence of MWB big-packets
/// (<see cref="LegacyPackageType.ClipboardText"/> or
/// <see cref="LegacyPackageType.ClipboardImage"/> chunks + terminating
/// <see cref="LegacyPackageType.ClipboardDataEnd"/>), and reassemble the
/// reverse direction for text. Mirrors <c>Core/Clipboard.cs:253-373</c>.
/// </summary>
/// <remarks>
/// <para>
/// MWB's "small data" clipboard path streams these packets on the
/// <b>control</b> TCP connection (port 15101) — no separate clipboard port
/// hand-shake is needed for payloads up to <see cref="MaxInlineBytes"/>. See
/// <c>Core/Receiver.cs:361-379</c>. A receiver gives up on a transfer once
/// about 100 other packets arrived inside it, so the sender writes all of
/// its packets without a break.
/// </para>
/// <para>
/// The chunked payload is <see cref="MwbClipboardTextCodec"/>'s Deflate
/// stream for text and the PNG file for an image. The final chunk is
/// zero-padded to <see cref="LegacyDATA.ClipboardChunkSize"/>; both formats
/// mark their own end, which makes the padding harmless.
/// </para>
/// </remarks>
public static class LegacyClipboardFraming
{
    /// <summary>
    /// Largest payload MWB sends this way
    /// (<c>MAX_CLIPBOARD_DATA_SIZE_CAN_BE_SENT_INSTANTLY_TCP</c>); above it
    /// the content goes over the clipboard port.
    /// </summary>
    public const int MaxInlineBytes = 1024 * 1024;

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
    /// exceeds <see cref="MaxInlineBytes"/> (larger text is not sent over the
    /// clipboard port).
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
        return bytes.Length > MaxInlineBytes
            ? []
            : Split(LegacyPackageType.ClipboardText, bytes, selfId, target, nextPacketId);
    }

    /// <summary>
    /// Like <see cref="Encode"/> for an image: <paramref name="png"/> as
    /// <see cref="LegacyPackageType.ClipboardImage"/> packets and the
    /// terminator. At most <see cref="MaxInlineBytes"/>.
    /// </summary>
    public static IReadOnlyList<LegacyDATA> EncodeImage(
        ReadOnlySpan<byte> png,
        MachineId selfId,
        MachineId target,
        Func<int> nextPacketId)
    {
        ArgumentNullException.ThrowIfNull(nextPacketId);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(png.Length, MaxInlineBytes, nameof(png));
        return Split(LegacyPackageType.ClipboardImage, png, selfId, target, nextPacketId);
    }

    private static List<LegacyDATA> Split(
        LegacyPackageType type,
        ReadOnlySpan<byte> bytes,
        MachineId selfId,
        MachineId target,
        Func<int> nextPacketId)
    {
        var chunkCount = (bytes.Length + LegacyDATA.ClipboardChunkSize - 1) / LegacyDATA.ClipboardChunkSize;
        var packets = new List<LegacyDATA>(chunkCount + 1);
        var des = target == MachineId.None ? (uint)LegacyIdReserved.All : target.Value;

        Span<byte> chunk = stackalloc byte[LegacyDATA.ClipboardChunkSize];
        for (var offset = 0; offset < bytes.Length; offset += LegacyDATA.ClipboardChunkSize)
        {
            var len = Math.Min(LegacyDATA.ClipboardChunkSize, bytes.Length - offset);
            chunk.Clear();
            bytes.Slice(offset, len).CopyTo(chunk);

            var packet = new LegacyDATA
            {
                Type = type,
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
