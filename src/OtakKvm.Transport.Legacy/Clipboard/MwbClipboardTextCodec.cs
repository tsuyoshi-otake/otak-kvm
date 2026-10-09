using System.IO.Compression;
using System.Text;

namespace OtakKvm.Transport.Legacy.Clipboard;

/// <summary>
/// The byte payload MWB carries in its inline clipboard-text transfer
/// (<c>ClipboardText</c> chunks + <c>ClipboardDataEnd</c>): a raw
/// Deflate stream (no zlib/gzip header) of UTF-16LE text. The decompressed
/// text may hold several formats joined by <see cref="FormatSeparator"/>,
/// each starting with a 3-character tag (<c>TXT</c>, <c>RTF</c>,
/// <c>HTM</c>); an untagged first segment is plain text. Mirrors
/// PowerToys <c>Clipboard.CheckClipboardEx</c> / <c>SetClipboardData</c>.
/// </summary>
/// <remarks>
/// Only the plain-text format is produced and consumed: RTF and HTML
/// segments from a peer are skipped.
/// </remarks>
public static class MwbClipboardTextCodec
{
    /// <summary>MWB's <c>TEXT_TYPE_SEP</c>.</summary>
    public const string FormatSeparator = "{4CFF57F7-BEDD-43d5-AE8F-27A61E886F2F}";

    /// <summary>
    /// Largest compressed payload MWB sends inline
    /// (<c>MAX_CLIPBOARD_DATA_SIZE_CAN_BE_SENT_INSTANTLY_TCP</c>). Above it
    /// MWB switches to the clipboard-port pull path, which this codec does
    /// not cover.
    /// </summary>
    public const int MaxInlineCompressedBytes = 1024 * 1024;

    /// <summary>
    /// Upper bound on decompressed bytes accepted from a peer, so a small
    /// hostile Deflate stream cannot expand without limit.
    /// </summary>
    public const int MaxDecompressedBytes = 32 * 1024 * 1024;

    private const string TextTag = "TXT";
    private const int TagLength = 3;

    /// <summary>
    /// Encode <paramref name="text"/> as a tagged plain-text segment and
    /// Deflate-compress it. The tag keeps text that itself begins with
    /// "RTF" or "HTM" from being read as another format.
    /// </summary>
    public static byte[] Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var raw = Encoding.Unicode.GetBytes(TextTag + text);
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(raw);
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Decode a reassembled payload (trailing zero padding allowed).
    /// Returns <see langword="null"/> when the payload is not a valid
    /// Deflate stream, exceeds <see cref="MaxDecompressedBytes"/>, or holds
    /// no plain-text segment.
    /// </summary>
    public static string? Decode(ReadOnlySpan<byte> payload) => Decode(payload, out _);

    /// <summary>
    /// <see cref="Decode(ReadOnlySpan{byte})"/> that also says why decoding
    /// failed, for diagnostics (<see cref="MwbClipboardDecodeFailure.None"/>
    /// on success).
    /// </summary>
    public static string? Decode(ReadOnlySpan<byte> payload, out MwbClipboardDecodeFailure failure)
    {
        byte[] raw;
        try
        {
            raw = Inflate(payload);
        }
        catch (InvalidDataException)
        {
            failure = MwbClipboardDecodeFailure.InvalidDeflate;
            return null;
        }
        catch (PayloadTooLargeException)
        {
            failure = MwbClipboardDecodeFailure.TooLarge;
            return null;
        }

        failure = MwbClipboardDecodeFailure.None;

        // An odd trailing byte cannot be a UTF-16 code unit; drop it.
        var decoded = Encoding.Unicode.GetString(raw, 0, raw.Length & ~1);
        var segments = decoded.Split(FormatSeparator, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i].Trim('\0');
            if (segment.Length == 0)
            {
                continue;
            }

            if (segment.StartsWith(TextTag, StringComparison.Ordinal))
            {
                return segment[TagLength..];
            }

            var tagged = segment.StartsWith("RTF", StringComparison.Ordinal)
                || segment.StartsWith("HTM", StringComparison.Ordinal);
            if (!tagged && i == 0)
            {
                return segment;
            }
        }

        failure = MwbClipboardDecodeFailure.NoTextSegment;
        return null;
    }

    private static byte[] Inflate(ReadOnlySpan<byte> payload)
    {
        using var input = new MemoryStream(payload.ToArray(), writable: false);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > MaxDecompressedBytes)
            {
                throw new PayloadTooLargeException();
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private sealed class PayloadTooLargeException : Exception;
}

/// <summary>Why <see cref="MwbClipboardTextCodec.Decode(ReadOnlySpan{byte}, out MwbClipboardDecodeFailure)"/> returned null.</summary>
public enum MwbClipboardDecodeFailure
{
    None,

    /// <summary>The payload is not a raw Deflate stream (corrupt or misassembled).</summary>
    InvalidDeflate,

    /// <summary>It inflates past <see cref="MwbClipboardTextCodec.MaxDecompressedBytes"/>.</summary>
    TooLarge,

    /// <summary>It inflated, but holds only RTF / HTML (or empty) segments.</summary>
    NoTextSegment,
}
