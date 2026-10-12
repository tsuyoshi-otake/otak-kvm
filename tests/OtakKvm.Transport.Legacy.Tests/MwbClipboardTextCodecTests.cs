using System.IO.Compression;
using System.Text;
using OtakKvm.Transport.Legacy.Clipboard;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// The inline clipboard-text payload must match what PowerToys MWB
/// (<c>Clipboard.CheckClipboardEx</c> / <c>SetClipboardData</c>) sends and
/// accepts: raw Deflate of UTF-16LE text, optionally holding several
/// TXT/RTF/HTM segments joined by MWB's separator GUID. The PowerToys-shaped
/// payloads here are built independently of the codec's encoder.
/// </summary>
public sealed class MwbClipboardTextCodecTests
{
    private const string Sep = "{4CFF57F7-BEDD-43d5-AE8F-27A61E886F2F}";

    [Fact]
    public void Encode_IsRawDeflateOfTaggedUtf16Text()
    {
        var payload = MwbClipboardTextCodec.Encode("hello クリップボード");

        Inflate(payload).ShouldBe(Encoding.Unicode.GetBytes("TXThello クリップボード"));
    }

    [Fact]
    public void Decode_PowerToysUntaggedText_WithBufferPadding()
    {
        // CheckClipboardEx sends MemoryStream.GetBuffer(): the deflate bytes
        // followed by unused capacity, then the 48-byte chunk zero padding.
        var payload = PowerToysPayload("plain text from MWB", trailingZeros: 300);

        MwbClipboardTextCodec.Decode(payload).ShouldBe("plain text from MWB");
    }

    [Fact]
    public void Decode_MultiFormatPayload_TakesTheTxtSegment()
    {
        var payload = PowerToysPayload(
            "RTF{\rtf1 bold}" + Sep + "HTM<b>bold</b>" + Sep + "TXTbold", trailingZeros: 17);

        MwbClipboardTextCodec.Decode(payload).ShouldBe("bold");
    }

    [Fact]
    public void Decode_OnlyRichFormats_ReturnsNull()
    {
        var payload = PowerToysPayload("RTF{\rtf1 x}" + Sep + "HTM<i>x</i>", trailingZeros: 0);

        MwbClipboardTextCodec.Decode(payload, out var failure).ShouldBeNull();
        failure.ShouldBe(MwbClipboardDecodeFailure.NoTextSegment);
    }

    [Fact]
    public void RoundTrip_TextThatStartsWithAFormatTag_IsKeptVerbatim()
    {
        foreach (var text in new[] { "RTF is a format", "HTML", "TXT", "", "line1\r\nline2\t\u00e9" })
        {
            MwbClipboardTextCodec.Decode(MwbClipboardTextCodec.Encode(text)).ShouldBe(text);
        }
    }

    [Fact]
    public void Decode_InvalidDeflate_ReturnsNull()
    {
        MwbClipboardTextCodec.Decode(Enumerable.Repeat((byte)0xFF, 96).ToArray(), out var failure).ShouldBeNull();
        failure.ShouldBe(MwbClipboardDecodeFailure.InvalidDeflate);
    }

    [Fact]
    public void Decode_PayloadExpandingPastTheBound_ReturnsNull()
    {
        // 40 MiB of zeros compresses to about 40 KiB.
        var bomb = Deflate(new byte[40 * 1024 * 1024]);
        bomb.Length.ShouldBeLessThan(MwbClipboardTextCodec.MaxInlineCompressedBytes);

        MwbClipboardTextCodec.Decode(bomb, out var failure).ShouldBeNull();
        failure.ShouldBe(MwbClipboardDecodeFailure.TooLarge);
    }

    private static byte[] PowerToysPayload(string text, int trailingZeros)
    {
        var deflated = Deflate(Encoding.Unicode.GetBytes(text));
        var padded = new byte[deflated.Length + trailingZeros];
        deflated.CopyTo(padded, 0);
        return padded;
    }

    private static byte[] Deflate(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var d = new DeflateStream(ms, CompressionMode.Compress, leaveOpen: true))
        {
            d.Write(raw);
        }

        return ms.ToArray();
    }

    private static byte[] Inflate(byte[] payload)
    {
        using var input = new MemoryStream(payload);
        using var d = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        d.CopyTo(output);
        return output.ToArray();
    }
}
