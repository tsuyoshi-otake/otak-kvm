using System.Globalization;
using System.Text;

namespace OtakKvm.Transport.Legacy.Clipboard;

/// <summary>What a 15100 transfer carries, read from its label. Logs use
/// this instead of the label, which may be a file name.</summary>
public enum LegacyClipboardKind
{
    Other,
    Text,
    Image,
    File,
}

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

    /// <summary>
    /// The largest payload either side accepts: MWB refuses to send a
    /// dropped file over 100 MB, and the receiver refuses a header that
    /// announces more (or a negative size) before allocating anything.
    /// </summary>
    public const long MaxDataSize = 100L * 1024 * 1024;

    private const string FilePrefix = "file:";
    private const char NameSeparator = '\\';
    private const string ImageLabel = "image";

    /// <summary>
    /// The header of a file transfer: the label is <c>file:\</c> and the name.
    /// MWB takes the label for a path and saves under its last part, which
    /// needs the separator: <c>file:a.txt</c> is a name with a colon in it. A
    /// bare name would be clipboard content to MWB when it starts with
    /// "image" or "text".
    /// </summary>
    public static LegacyClipboardHeader ForFile(long dataSize, string fileName) =>
        new(dataSize, FilePrefix + NameSeparator + fileName);

    /// <summary>The header of an image transfer, as MWB writes it.</summary>
    public static LegacyClipboardHeader ForImage(long dataSize) => new(dataSize, ImageLabel);

    public LegacyClipboardKind Kind =>
        Label.StartsWith(FilePrefix, StringComparison.Ordinal) ? LegacyClipboardKind.File
        : Label.StartsWith(ImageLabel, StringComparison.Ordinal) ? LegacyClipboardKind.Image
        : Label.StartsWith("text", StringComparison.Ordinal) ? LegacyClipboardKind.Text
        : LegacyClipboardKind.Other;

    /// <summary>
    /// The name the sender gave a file transfer, as sent (it may hold a path or
    /// characters Windows does not allow) without the separator of
    /// <see cref="ForFile"/>, which otak-kvm up to 0.1.14 did not write; null
    /// for other kinds.
    /// </summary>
    public string? FileName =>
        Kind != LegacyClipboardKind.File ? null
        : Label.AsSpan(FilePrefix.Length).StartsWith([NameSeparator]) ? Label[(FilePrefix.Length + 1)..]
        : Label[FilePrefix.Length..];

    /// <summary>True when <see cref="DataSize"/> is between 0 and <see cref="MaxDataSize"/>.</summary>
    public bool HasAcceptableSize => DataSize is >= 0 and <= MaxDataSize;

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
