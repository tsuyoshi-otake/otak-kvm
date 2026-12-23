using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OtakKvm.App.ClipboardSharing;
using OtakKvm.Core;

namespace OtakKvm.App.Tests;

/// <summary>
/// Pictures from the clipboard become PNG, and PNG becomes a clipboard bitmap,
/// without losing a pixel.
/// </summary>
public sealed class ClipboardImageCodecTests
{
    // 2 x 1: a red and a blue pixel (BGRA) with the given alpha.
    private static BitmapSource Picture(byte alpha)
    {
        var picture = BitmapSource.Create(
            2, 1, 96, 96, PixelFormats.Bgra32, palette: null, new byte[] { 0, 0, 255, alpha, 255, 0, 0, alpha }, stride: 8);
        picture.Freeze();
        return picture;
    }

    private static byte[] PixelsOf(byte[] png)
    {
        var picture = new PngBitmapDecoder(
            new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        var pixels = new byte[picture.PixelWidth * picture.PixelHeight * 4];
        new FormatConvertedBitmap(picture, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, picture.PixelWidth * 4, 0);
        return pixels;
    }

    // PrintScreen leaves alpha 0 in every pixel; kept, the picture would
    // arrive fully transparent.
    [Theory]
    [InlineData(0)]
    [InlineData(255)]
    public void Encode_GivesTheSameOpaquePixels(byte alpha)
    {
        var png = ClipboardImageCodec.Encode(Picture(alpha)).ShouldNotBeNull();

        ClipboardPng.Parse(png).ShouldBe(new PngLayout(png.Length, 2));
        PixelsOf(png).ShouldBe(new byte[] { 0, 0, 255, 255, 255, 0, 0, 255 });
    }

    // CF_DIB: a BITMAPINFOHEADER and rows padded to 4 bytes, no file header.
    [Fact]
    public void ToDib_GivesAnUncompressed24BitBitmap()
    {
        var png = ClipboardImageCodec.Encode(Picture(255)).ShouldNotBeNull();

        var dib = ClipboardImageCodec.ToDib(png);

        dib.Length.ShouldBe(40 + 8);
        BitConverter.ToInt32(dib, 0).ShouldBe(40);
        BitConverter.ToInt32(dib, 4).ShouldBe(2);
        BitConverter.ToInt32(dib, 8).ShouldBe(1);
        BitConverter.ToInt16(dib, 14).ShouldBe((short)24);
        BitConverter.ToInt32(dib, 16).ShouldBe(0);
        dib[40..46].ShouldBe(new byte[] { 0, 0, 255, 255, 0, 0 });
    }

    [Fact]
    public void ToDib_ThrowsForADamagedPng()
    {
        var png = ClipboardImageCodec.Encode(Picture(255)).ShouldNotBeNull();

        Should.Throw<Exception>(() => ClipboardImageCodec.ToDib([.. png[..40], .. new byte[40]]));
    }

    [Fact]
    public void Encode_OfTheSamePicture_GivesTheSameBytes()
    {
        ClipboardImageCodec.Encode(Picture(255)).ShouldBe(ClipboardImageCodec.Encode(Picture(255)));
    }

    [Fact]
    public void Encode_RefusesMorePixelsThanAreShared()
    {
        // One bit per pixel keeps the test's own picture small.
        const int width = 65_536;
        const int height = (int)(ClipboardPng.MaxPixels / width) + 1;
        var picture = BitmapSource.Create(
            width, height, 96, 96, PixelFormats.BlackWhite, null, new byte[width / 8 * height], width / 8);
        picture.Freeze();

        ClipboardImageCodec.Encode(picture).ShouldBeNull();
    }

    [Fact]
    public void ExtractPng_DropsWhatFollowsThePng_AndRefusesOtherData()
    {
        var png = ClipboardImageCodec.Encode(Picture(255)).ShouldNotBeNull();

        ClipboardImageCodec.ExtractPng([.. png, 0, 0, 0, 0]).ShouldBe(png);
        ClipboardImageCodec.ExtractPng(png[..^1]).ShouldBeNull();
        ClipboardImageCodec.ExtractPng([1, 2, 3]).ShouldBeNull();
    }
}
