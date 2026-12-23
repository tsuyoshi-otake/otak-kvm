using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Transport.Legacy.Clipboard;

/// <summary>
/// Handshake packet used on the port-15100 subconnection. Mirrors
/// <c>Core/Clipboard.cs:804-846</c> — a single 64-byte
/// <see cref="LegacyDATA"/> whose <c>Type</c> is <see cref="LegacyPackageType.Clipboard"/>
/// (or <see cref="LegacyPackageType.ClipboardPush"/>), <c>Src</c> is the
/// sender's <see cref="MachineId"/>, and <c>MachineName</c> carries the
/// friendly hostname. Unlike the 15101 control channel this packet is not
/// framed with magic / checksum — only raw bytes over the CryptoStream.
/// </summary>
public static class LegacyClipboardHandshake
{
    /// <summary>Total on-wire size of the handshake packet (64 bytes).</summary>
    public const int WireSize = LegacyDATA.BigSize;

    /// <summary>
    /// <see cref="LegacyDATA.PostAction"/> of a push whose file goes to the
    /// receiver's <c>Desktop\MouseWithoutBorders</c> folder
    /// (<c>ClipboardPostAction.Desktop</c>). With 0 MWB keeps the file in a
    /// hidden folder and only puts it on the clipboard.
    /// </summary>
    public const uint SaveToDesktopFolder = 1;

    /// <summary>The 15100 clipboard connection, for <see cref="MwbSecureStreams"/>.</summary>
    public static MwbChannel Channel { get; } = new(Purpose: 1, IsHandshakePacketHead);

    /// <summary>
    /// <see cref="Crypto.MwbFirstPacketValidator"/> for the 15100
    /// subconnection: the first packet is this handshake, an int32
    /// <see cref="LegacyPackageType.Clipboard"/> / <see cref="LegacyPackageType.ClipboardPush"/>
    /// with no magic stamped, so bytes 1..3 are zero. <paramref name="magic"/>
    /// is unused for that reason.
    /// </summary>
    public static bool IsHandshakePacketHead(ReadOnlySpan<byte> packetHead, uint magic) =>
        packetHead.Length >= PackageHeader.HeaderSize
        && (packetHead[0] == (byte)LegacyPackageType.Clipboard
            || packetHead[0] == (byte)LegacyPackageType.ClipboardPush)
        && packetHead[1] == 0
        && packetHead[2] == 0
        && packetHead[3] == 0;

    /// <summary>
    /// Build a handshake packet. Set <paramref name="push"/> true to indicate
    /// the sender is pushing data without a prior <c>ClipboardAsk</c>.
    /// </summary>
    public static LegacyDATA Build(MachineId selfId, string selfName, bool push = false)
    {
        ArgumentNullException.ThrowIfNull(selfName);
        var pkt = new LegacyDATA
        {
            Type = push ? LegacyPackageType.ClipboardPush : LegacyPackageType.Clipboard,
            Id = 0,
            Src = selfId.Value,
            Des = 0,
        };
        pkt.WriteMachineName(selfName);
        return pkt;
    }

    /// <summary>
    /// Write a handshake packet to <paramref name="encryptStream"/> and read
    /// the peer's reply from <paramref name="decryptStream"/>. Returns the
    /// parsed peer handshake on success; throws on malformed input.
    /// </summary>
    public static async Task<LegacyDATA> ExchangeAsync(
        Stream encryptStream,
        Stream decryptStream,
        LegacyDATA outgoing,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(encryptStream);
        ArgumentNullException.ThrowIfNull(decryptStream);

        var outBytes = new byte[WireSize];
        outgoing.AsBytes()[..WireSize].CopyTo(outBytes);
        await encryptStream.WriteAsync(outBytes, ct).ConfigureAwait(false);
        await encryptStream.FlushAsync(ct).ConfigureAwait(false);

        var inBytes = new byte[WireSize];
        var total = 0;
        while (total < WireSize)
        {
            var n = await decryptStream.ReadAsync(
                inBytes.AsMemory(total, WireSize - total), ct).ConfigureAwait(false);
            if (n == 0)
            {
                throw new EndOfStreamException(
                    $"Peer closed during clipboard handshake ({total}/{WireSize} bytes).");
            }

            total += n;
        }

        var peer = LegacyDATA.FromBytes(inBytes);
        if (peer.Type is not (LegacyPackageType.Clipboard or LegacyPackageType.ClipboardPush))
        {
            throw new InvalidDataException(
                $"Unexpected clipboard handshake type: {peer.Type}");
        }

        return peer;
    }
}
