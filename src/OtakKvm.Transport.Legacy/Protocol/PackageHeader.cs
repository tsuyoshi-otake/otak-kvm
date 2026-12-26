using System.Runtime.Intrinsics;

namespace OtakKvm.Transport.Legacy.Protocol;

/// <summary>
/// Utilities for the 4-byte wire header that prefixes every packet. The
/// header overlays the first 4 bytes of a <see cref="LegacyDATA"/> struct:
/// <list type="bullet">
///   <item><c>bytes[0]</c> — low byte of <see cref="LegacyPackageType"/>.</item>
///   <item><c>bytes[1]</c> — checksum (sum of bytes[2..32]).</item>
///   <item><c>bytes[2]</c> — <c>(MagicNumber &gt;&gt; 16) &amp; 0xFF</c>.</item>
///   <item><c>bytes[3]</c> — <c>(MagicNumber &gt;&gt; 24) &amp; 0xFF</c>.</item>
/// </list>
/// See docs/PROTOCOL-LEGACY.md §4.
/// </summary>
public static class PackageHeader
{
    public const int HeaderSize = 4;

    /// <summary>
    /// Write the magic-number bytes into <paramref name="packet"/> and compute
    /// the checksum. This mirrors MWB's <c>TcpSendData</c> hot loop
    /// (<c>SocketStuff.cs:508-514</c>):
    /// <code>
    /// bytes[3] = (byte)((magic >> 24) &amp; 0xFF);
    /// bytes[2] = (byte)((magic >> 16) &amp; 0xFF);
    /// bytes[1] = 0;
    /// for (int i = 2; i &lt; 32; i++) bytes[1] += bytes[i];
    /// </code>
    /// </summary>
    /// <param name="packet">
    /// Packet buffer. The first <see cref="LegacyDATA.SmallSize"/> bytes are
    /// required; any trailing bytes (big-packet MachineName at 32-63) are
    /// ignored by the checksum and magic, matching MWB.
    /// </param>
    /// <param name="magicNumber">Session magic number (see MwbMagicNumber).</param>
    public static void Stamp(Span<byte> packet, uint magicNumber)
    {
        if (packet.Length < LegacyDATA.SmallSize)
        {
            throw new ArgumentException(
                $"Packet buffer must be at least {LegacyDATA.SmallSize} bytes.",
                nameof(packet));
        }

        packet[3] = (byte)((magicNumber >> 24) & 0xFF);
        packet[2] = (byte)((magicNumber >> 16) & 0xFF);
        packet[1] = Checksum(packet);
    }

    /// <summary>
    /// Sum of bytes[2..32], modulo 256. A packet is exactly two 128-bit
    /// vectors, which every x64 and Arm64 CPU has (#81); wider ones would only
    /// add the step that folds them back.
    /// </summary>
    private static byte Checksum(ReadOnlySpan<byte> packet)
    {
        var sums = Vector128.Create(packet[..Vector128<byte>.Count])
            + Vector128.Create(packet.Slice(Vector128<byte>.Count, Vector128<byte>.Count));
        return (byte)(Vector128.Sum(sums) - packet[0] - packet[1]);
    }

    /// <summary>
    /// Validate a received packet's magic and checksum. Returns
    /// <see langword="false"/> if either mismatches. Afterwards, callers
    /// should zero bytes[1..3] before interpreting the payload (MWB
    /// <c>SocketStuff.cs:555</c>).
    /// </summary>
    public static bool Validate(ReadOnlySpan<byte> packet, uint magicNumber)
    {
        if (packet.Length < LegacyDATA.SmallSize)
        {
            return false;
        }

        var observedMagic = (packet[3] << 24) | (packet[2] << 16);
        if (observedMagic != (int)(magicNumber & 0xFFFF0000u))
        {
            return false;
        }

        return packet[1] == Checksum(packet);
    }

    /// <summary>
    /// Zero out the header bytes (1..3) after validation. Matches MWB's
    /// <c>SocketStuff.cs:555</c>. The <see cref="LegacyPackageType"/> value
    /// in byte 0 is preserved.
    /// </summary>
    public static void Erase(Span<byte> packet)
    {
        if (packet.Length < PackageHeader.HeaderSize)
        {
            return;
        }

        packet[1] = 0;
        packet[2] = 0;
        packet[3] = 0;
    }
}
