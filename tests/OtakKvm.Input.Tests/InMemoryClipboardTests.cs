using OtakKvm.Clipboard;

namespace OtakKvm.Input.Tests;

public sealed class InMemoryClipboardTests
{
    [Fact]
    public async Task Text_SetGet_RoundTrips()
    {
        var clip = new InMemoryClipboardAccessor();
        await clip.SetTextAsync("hello");
        Assert.Equal("hello", await clip.GetTextAsync());
    }

    [Fact]
    public async Task Image_SetGet_RoundTrips()
    {
        var clip = new InMemoryClipboardAccessor();
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        await clip.SetImagePngAsync(png);

        var roundTrip = await clip.GetImagePngAsync();
        Assert.Equal(png, roundTrip);
    }

    [Fact]
    public async Task Image_Change_FiresEvent()
    {
        var clip = new InMemoryClipboardAccessor();
        byte[]? observed = null;
        clip.ImageChanged += bytes => observed = bytes;

        var payload = new byte[] { 1, 2, 3 };
        await clip.SetImagePngAsync(payload);

        Assert.Equal(payload, observed);
    }

    [Fact]
    public async Task Text_Empty_InitialGetReturnsNull()
    {
        var clip = new InMemoryClipboardAccessor();
        Assert.Null(await clip.GetTextAsync());
    }
}
