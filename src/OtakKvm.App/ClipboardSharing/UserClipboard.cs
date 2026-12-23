using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace OtakKvm.App.ClipboardSharing;

/// <summary>
/// Access to the user's clipboard through WPF. Must be called on the UI
/// (STA) thread. Another process often holds the clipboard open for a
/// moment, so each access retries briefly before giving up.
/// </summary>
internal static class UserClipboard
{
    private const int Attempts = 5;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(50);

    // The registered format browsers, Office and the Snipping Tool use.
    private const string PngFormat = "PNG";

    // Marks an image this App put on the clipboard for a peer.
    private const string FromPeerFormat = "otak-kvm.FromPeer";

    // Formats apps (password managers, Windows' own clipboard history rules)
    // set to ask clipboard monitors to leave the content alone, and the mark
    // of an image that came from a peer. Text needs no mark: it reads back
    // exactly as written, so ClipboardEchoGuard recognises it.
    private static readonly string[] DoNotShareFormats =
    [
        "ExcludeClipboardContentFromMonitorProcessing",
        "Clipboard Viewer Ignore",
        FromPeerFormat,
    ];

    /// <summary>
    /// What to share of the current clipboard: its text, or its image when it
    /// holds no text. Null when it holds neither, asks not to be monitored,
    /// came from a peer, or stayed locked through every attempt.
    /// </summary>
    public static async Task<ClipboardContent?> ReadAsync()
    {
        // Only the clipboard itself is read here; the picture is encoded on
        // another thread, after the clipboard is released.
        return await RetryAsync(ReadRaw) switch
        {
            string text => new ClipboardText(text),
            byte[] png => new ClipboardImage(png),
            BitmapSource picture => await Task.Run(() => ClipboardImageCodec.Encode(picture)) is { } encoded
                ? new ClipboardImage(encoded)
                : null,
            _ => null,
        };
    }

    /// <summary>
    /// Puts <paramref name="content"/> on the clipboard; false when it stayed
    /// locked. Throws for an image that cannot be decoded.
    /// </summary>
    public static async Task<bool> WriteAsync(ClipboardContent content)
    {
        var data = new DataObject();
        switch (content)
        {
            case ClipboardText text:
                data.SetData(DataFormats.UnicodeText, text.Text);
                break;
            case ClipboardImage image:
                // The original bytes for programs that take PNG (they keep
                // transparency), a bitmap for all others. Not SetImage: given
                // a picture decoded on another thread, WPF puts empty bitmap
                // entries on the clipboard and reports no error.
                data.SetData(DataFormats.Dib, new MemoryStream(await Task.Run(() => ClipboardImageCodec.ToDib(image.Png)), writable: false));
                data.SetData(PngFormat, new MemoryStream(image.Png, writable: false));
                data.SetData(FromPeerFormat, new MemoryStream([1], writable: false));
                break;
        }

        return await RetryAsync<object>(() =>
        {
            // copy: true keeps the content available after the App exits.
            System.Windows.Clipboard.SetDataObject(data, copy: true);
            return data;
        }) is not null;
    }

    // A string, the bytes of a PNG, a frozen BitmapSource, or null.
    private static object? ReadRaw()
    {
        var data = System.Windows.Clipboard.GetDataObject();
        if (data is null || DoNotShareFormats.Any(data.GetDataPresent))
        {
            return null;
        }

        // An empty text next to a picture says nothing about it.
        var text = data.GetDataPresent(DataFormats.UnicodeText) ? data.GetData(DataFormats.UnicodeText) as string : null;
        if (!string.IsNullOrEmpty(text))
        {
            return text;
        }

        if (data.GetDataPresent(PngFormat)
            && data.GetData(PngFormat) is MemoryStream stream
            && ClipboardImageCodec.ExtractPng(stream.ToArray()) is { } png)
        {
            return png;
        }

        if (data.GetDataPresent(DataFormats.Bitmap) && data.GetData(DataFormats.Bitmap) is BitmapSource picture)
        {
            picture.Freeze();
            return picture;
        }

        return text;
    }

    // Null also when every attempt found the clipboard locked.
    private static async Task<T?> RetryAsync<T>(Func<T?> access)
        where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return access();
            }
            catch (COMException) when (attempt < Attempts)
            {
                await Task.Delay(RetryDelay).ConfigureAwait(true);
            }
            catch (COMException)
            {
                return null;
            }
        }
    }
}
