using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OtakKvm.Core;

namespace OtakKvm.App.ClipboardSharing;

/// <summary>
/// Converts between WPF pictures and the PNG the machines exchange. Works on
/// any thread; the callers keep it off the UI thread, because a 4K picture
/// takes a few hundred milliseconds.
/// </summary>
internal static class ClipboardImageCodec
{
    private const int BmpFileHeaderLength = 14;

    /// <summary>
    /// The PNG in the bytes of a "PNG" clipboard entry, without what follows
    /// it: clipboard memory is often a little larger than what was put there.
    /// Null when it holds none.
    /// </summary>
    public static byte[]? ExtractPng(byte[] data) =>
        ClipboardPng.Parse(data) is { } layout ? data[..layout.Length] : null;

    /// <summary>
    /// Encodes <paramref name="picture"/> (frozen) without its alpha channel:
    /// screenshots often have alpha 0 everywhere, which would arrive as a
    /// fully transparent picture. Null when it has more pixels than are shared.
    /// </summary>
    public static byte[]? Encode(BitmapSource picture)
    {
        if ((long)picture.PixelWidth * picture.PixelHeight > ClipboardPng.MaxPixels)
        {
            return null;
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(
            new FormatConvertedBitmap(picture, PixelFormats.Bgr24, destinationPalette: null, alphaThreshold: 0)));
        using var png = new MemoryStream();
        encoder.Save(png);
        return png.ToArray();
    }

    /// <summary>
    /// Decodes <paramref name="png"/> into the CF_DIB form of the clipboard,
    /// which has no transparency. The Service has already checked its size and
    /// pixel count. Throws for a damaged one.
    /// </summary>
    public static byte[] ToDib(byte[] png)
    {
        using var stream = new MemoryStream(png, writable: false);
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var encoder = new BmpBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(
            new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgr24, destinationPalette: null, alphaThreshold: 0)));
        using var bmp = new MemoryStream();
        encoder.Save(bmp);

        // A BMP file is a CF_DIB behind a file header.
        return bmp.GetBuffer()[BmpFileHeaderLength..(int)bmp.Length];
    }
}
