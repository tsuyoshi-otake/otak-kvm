using OtakKvm.Input.Interop;

namespace OtakKvm.Input.State;

/// <summary>
/// Snapshot of the local virtual desktop geometry. Used by
/// <see cref="CoordinateMapper"/> to convert between pixel coordinates and
/// the 0–65535 normalized space that MWB and the Win32 SendInput ABSOLUTE
/// flag both expect.
/// </summary>
public readonly record struct ScreenConfiguration(
    int VirtualLeft,
    int VirtualTop,
    int VirtualWidth,
    int VirtualHeight)
{
    public int VirtualRight => VirtualLeft + VirtualWidth;
    public int VirtualBottom => VirtualTop + VirtualHeight;

    /// <summary>
    /// Sample the system's current virtual desktop metrics. The virtual
    /// desktop spans all monitors — on a two-monitor setup with a portrait
    /// display left of a landscape, <see cref="VirtualLeft"/> is typically
    /// negative. See <c>GetSystemMetrics</c> docs for SM_XVIRTUALSCREEN.
    /// </summary>
    public static ScreenConfiguration Snapshot() => new(
        VirtualLeft: NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN),
        VirtualTop: NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN),
        VirtualWidth: NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN),
        VirtualHeight: NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));
}
