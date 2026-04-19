using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace OtakKvm.Clipboard;

/// <summary>
/// OS-backed clipboard accessor using <c>System.Windows.Clipboard</c>.
/// Requires an STA thread with an active <see cref="Dispatcher"/> —
/// usually the WPF UI thread in the App process. The Service cannot
/// call this directly because it runs under LocalSystem without a UI
/// thread; it must route clipboard I/O through an App-side helper.
/// </summary>
public sealed class SystemClipboardAccessor : IClipboardAccessor
{
    private readonly Dispatcher _dispatcher;

    public SystemClipboardAccessor(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public ValueTask<string?> GetTextAsync(CancellationToken ct = default)
    {
        var text = _dispatcher.Invoke(() =>
        {
            try
            {
                return System.Windows.Clipboard.ContainsText()
                    ? System.Windows.Clipboard.GetText()
                    : null;
            }
            catch
            {
                return null;
            }
        });
        return ValueTask.FromResult(text);
    }

    public ValueTask SetTextAsync(string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        _dispatcher.Invoke(() =>
        {
            try { System.Windows.Clipboard.SetText(text); }
            catch { /* transient Clipboard errors are common on Windows */ }
        });
        TextChanged?.Invoke(text);
        return ValueTask.CompletedTask;
    }

    public event Action<string?>? TextChanged;

    public ValueTask<byte[]?> GetImagePngAsync(CancellationToken ct = default)
    {
        var bytes = _dispatcher.Invoke(() =>
        {
            try
            {
                if (!System.Windows.Clipboard.ContainsImage())
                {
                    return null;
                }

                var source = System.Windows.Clipboard.GetImage();
                if (source is null)
                {
                    return null;
                }

                using var ms = new MemoryStream();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                encoder.Save(ms);
                return ms.ToArray();
            }
            catch
            {
                return null;
            }
        });
        return ValueTask.FromResult(bytes);
    }

    public ValueTask SetImagePngAsync(byte[] pngBytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        _dispatcher.Invoke(() =>
        {
            try
            {
                using var ms = new MemoryStream(pngBytes);
                var decoder = BitmapDecoder.Create(
                    ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count > 0)
                {
                    System.Windows.Clipboard.SetImage(decoder.Frames[0]);
                }
            }
            catch
            {
                // Transient clipboard races — swallow.
            }
        });
        ImageChanged?.Invoke(pngBytes);
        return ValueTask.CompletedTask;
    }

    public event Action<byte[]>? ImageChanged;
}
