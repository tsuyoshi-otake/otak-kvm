using System.Buffers.Binary;
using OtakKvm.TestSupport;

namespace OtakKvm.Core.Tests;

/// <summary>What counts as a complete PNG, before anything decodes it.</summary>
public sealed class ClipboardPngTests
{
    [Fact]
    public void CompletePng_GivesItsLengthAndPixels()
    {
        ClipboardPng.Parse(PngSample.OfLength(300, width: 1920, height: 1080))
            .ShouldBe(new PngLayout(300, 1920 * 1080));
        ClipboardPng.Parse(PngSample.OfLength(PngSample.MinLength)).ShouldNotBeNull();
    }

    // MWB sends the whole buffer behind the PNG, zeros included.
    [Fact]
    public void BytesAfterTheEnd_AreNotCounted()
    {
        byte[] padded = [.. PngSample.OfLength(300), .. new byte[212]];

        ClipboardPng.Parse(padded).ShouldNotBeNull().Length.ShouldBe(300);
    }

    [Fact]
    public void HugeSize_IsReportedWithoutOverflow()
    {
        ClipboardPng.Parse(PngSample.OfLength(width: uint.MaxValue, height: 2)).ShouldNotBeNull()
            .Pixels.ShouldBe(2L * uint.MaxValue);
        // The product does not fit in a long; what is reported must not look small.
        ClipboardPng.Parse(PngSample.OfLength(width: uint.MaxValue, height: uint.MaxValue)).ShouldBeNull();
    }

    [Theory]
    [InlineData(0u, 5u)]
    [InlineData(5u, 0u)]
    public void PictureWithoutPixels_IsRefused(uint width, uint height)
    {
        ClipboardPng.Parse(PngSample.OfLength(width: width, height: height)).ShouldBeNull();
    }

    [Fact]
    public void AnyCutOffPng_IsRefused()
    {
        var png = PngSample.OfLength(120);

        for (var length = 0; length < png.Length; length++)
        {
            ClipboardPng.Parse(png.AsSpan(0, length)).ShouldBeNull($"cut at {length}");
        }
    }

    [Fact]
    public void ChunkLongerThanTheData_IsRefused()
    {
        var png = PngSample.OfLength(120);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(33), uint.MaxValue);

        ClipboardPng.Parse(png).ShouldBeNull();
    }

    [Fact]
    public void OtherData_IsRefused()
    {
        ClipboardPng.Parse([]).ShouldBeNull();
        ClipboardPng.Parse(new byte[500]).ShouldBeNull();

        var headerNotFirst = PngSample.OfLength(120);
        "IDAT"u8.CopyTo(headerNotFirst.AsSpan(12));
        ClipboardPng.Parse(headerNotFirst).ShouldBeNull();
    }
}
