using System.Globalization;
using System.Text;

namespace OtakKvm.Transport.Legacy.Clipboard;

/// <summary>
/// 1024-byte UTF-16LE header that precedes every big-payload clipboard
/// transfer on the MWB port-15100 subconnection. Wire-compatible with
/// <c>SocketStuff.cs:1700-1790</c>'s <c>headerString = "{dataSize}*{label}"</c>
/// pattern. Labels typically start with <c>image</c>, <c>text</c>, or a file
/// path.
/// </summary>
/// <remarks>
/// The string is stored as raw UTF-16 code units, zero-padded to exactly
/// 1024 bytes. Readers trim at the first pair of zero bytes and split on
/// '*'. See <c>Core/Clipboard.cs:515-553</c>.
/// </remarks>
public sealed record LegacyClipboardHeader(long DataSize, string Label)
{
    /// <summary>Total on-wire header size in bytes (always 1024).</summary>
    public const int WireSize = 1024;

    /// <summary>Serialize to 1024 UTF-16LE bytes, zero-padded.</summary>
    public byte[] ToBytes()
    {
        var header = new byte[WireSize];
        var headerString = $"{DataSize.ToString(CultureInfo.InvariantCulture)}*{Label}";
        var encoded = Encoding.Unicode.GetBytes(headerString);
        var copy = Math.Min(encoded.Length, WireSize);
        Array.Copy(encoded, header, copy);
        return header;
    }

    /// <summary>
    /// Parse a 1024-byte header. Returns null on a malformed header.
    /// </summary>
    public static LegacyClipboardHeader? TryParse(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < WireSize)
        {
            return null;
        }

        var decoded = DecodeTrimmed(raw[..WireSize]);
        var split = decoded.Split('*', 2);
        if (split.Length < 2
            || !long.TryParse(split[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size))
        {
            return null;
        }

        return new LegacyClipboardHeader(size, split[1]);
    }

    private static string DecodeTrimmed(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.Length;
        while (end >= 2 && bytes[end - 1] == 0 && bytes[end - 2] == 0)
        {
            end -= 2;
        }

        return Encoding.Unicode.GetString(bytes[..end]);
    }
}
