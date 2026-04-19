using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace OtakKvm.App;

/// <summary>
/// Topmost click-through window that shows a translucent "remote cursor
/// here" indicator while this machine is not the active KVM endpoint.
/// Mirrors MWB's <c>FrmMouseCursor</c> / <c>CustomCursor.cs:71-100</c>.
/// </summary>
/// <remarks>
/// Phase B-3 keeps the cursor centered on the primary screen — a follow-up
/// will feed the remote's live coordinates. The window is marked with the
/// <c>WS_EX_TRANSPARENT</c> extended style so mouse clicks fall through to
/// whatever is underneath; without this, the overlay would trap clicks.
/// </remarks>
public partial class CursorOverlay : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    public CursorOverlay()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        style |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW;
        _ = SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style));
    }

    public void MoveTo(int pixelX, int pixelY)
    {
        Left = pixelX - Width / 2;
        Top = pixelY - Height / 2;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
