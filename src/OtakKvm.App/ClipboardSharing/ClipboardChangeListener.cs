using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace OtakKvm.App.ClipboardSharing;

/// <summary>
/// Raises <see cref="Changed"/> on the UI thread whenever the clipboard
/// content changes, via a message-only window registered with
/// <c>AddClipboardFormatListener</c> (<c>WM_CLIPBOARDUPDATE</c>). Create
/// and dispose it on the UI thread.
/// </summary>
internal sealed class ClipboardChangeListener : IDisposable
{
    private const int WmClipboardUpdate = 0x031D;
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly HwndSource _source;
    private bool _disposed;

    public ClipboardChangeListener()
    {
        _source = new HwndSource(new HwndSourceParameters("otak-kvm-clipboard")
        {
            ParentWindow = HwndMessage,
            WindowStyle = 0,
        });
        _source.AddHook(WndProc);
        if (!AddClipboardFormatListener(_source.Handle))
        {
            var error = Marshal.GetLastPInvokeError();
            _source.Dispose();
            throw new InvalidOperationException($"AddClipboardFormatListener failed (Win32 error {error}).");
        }
    }

    /// <summary>The clipboard content changed (any process, this one included).</summary>
    public event EventHandler? Changed;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate)
        {
            Changed?.Invoke(this, EventArgs.Empty);
            handled = true;
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        RemoveClipboardFormatListener(_source.Handle);
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
