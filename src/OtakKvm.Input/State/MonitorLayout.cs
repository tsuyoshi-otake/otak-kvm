using OtakKvm.Input.Interop;

namespace OtakKvm.Input.State;

/// <summary>
/// One monitor's rectangle in virtual-desktop pixels; <see cref="Right"/>
/// and <see cref="Bottom"/> are exclusive, as in a Win32 <c>RECT</c>.
/// </summary>
public readonly record struct MonitorRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;

    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;

    /// <summary>
    /// <paramref name="x"/>/<paramref name="y"/> moved inside this monitor,
    /// at least <paramref name="inset"/> pixels from each edge (the center
    /// on an axis shorter than twice the inset).
    /// </summary>
    public (int X, int Y) ClampInside(int x, int y, int inset) =>
        (ClampAxis(x, Left, Right, inset), ClampAxis(y, Top, Bottom, inset));

    private static int ClampAxis(int value, int start, int end, int inset)
    {
        var low = start + inset;
        var high = end - 1 - inset;
        return low > high ? start + ((end - start) / 2) : Math.Clamp(value, low, high);
    }
}

/// <summary>
/// Where the monitors are. The virtual desktop
/// (<see cref="ScreenConfiguration"/>) is only their bounding box: with
/// monitors of different sizes, or placed in an L or a step, parts of it
/// have no monitor, and the cursor never goes there (#37).
/// </summary>
/// <remarks>
/// Coordinates are physical pixels when the process is per-monitor DPI
/// aware (the agent's manifest declares PerMonitorV2), the same space as
/// the low-level mouse hook's points and <c>SetCursorPos</c>.
/// </remarks>
public interface IMonitorLayout
{
    /// <summary>The monitor that contains the point, or <see langword="null"/> when none does.</summary>
    MonitorRect? MonitorAt(int x, int y);

    /// <summary>The monitor that contains the point, else the closest one.</summary>
    MonitorRect NearestTo(int x, int y);

    /// <summary>The primary monitor (the one whose top-left is 0,0).</summary>
    MonitorRect Primary { get; }
}

public static class MonitorLayoutExtensions
{
    /// <summary>
    /// Where the local cursor rests while a remote machine owns input: the
    /// center of the primary monitor, as in MWB. The center of the virtual
    /// desktop can fall where no monitor is; the cursor would then be
    /// clipped onto a monitor and stop matching the anchor that the
    /// absorbed moves are measured from.
    /// </summary>
    public static (int X, int Y) ParkPoint(this IMonitorLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var primary = layout.Primary;
        return (primary.Left + (primary.Width / 2), primary.Top + (primary.Height / 2));
    }
}

/// <summary>
/// <see cref="IMonitorLayout"/> over <c>MonitorFromPoint</c> and
/// <c>GetMonitorInfo</c>, asked on every call (both are cheap, and the
/// answer follows monitors being added, removed or rearranged). Never
/// throws: when Windows does not answer, the virtual desktop counts as one
/// monitor.
/// </summary>
public sealed class Win32MonitorLayout : IMonitorLayout
{
    public static Win32MonitorLayout Instance { get; } = new();

    private Win32MonitorLayout()
    {
    }

    public MonitorRect? MonitorAt(int x, int y)
    {
        var handle = NativeMethods.MonitorFromPoint(new NativeMethods.POINT { X = x, Y = y }, NativeMethods.MONITOR_DEFAULTTONULL);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        return TryGetRect(handle, out var rect) ? rect : VirtualDesktop();
    }

    public MonitorRect NearestTo(int x, int y) =>
        Query(new NativeMethods.POINT { X = x, Y = y }, NativeMethods.MONITOR_DEFAULTTONEAREST);

    public MonitorRect Primary =>
        Query(default, NativeMethods.MONITOR_DEFAULTTOPRIMARY);

    private static MonitorRect Query(NativeMethods.POINT point, uint flags)
    {
        var handle = NativeMethods.MonitorFromPoint(point, flags);
        return handle != IntPtr.Zero && TryGetRect(handle, out var rect) ? rect : VirtualDesktop();
    }

    private static bool TryGetRect(IntPtr monitor, out MonitorRect rect)
    {
        var info = new NativeMethods.MONITORINFO
        {
            CbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>(),
        };
        if (!NativeMethods.GetMonitorInfoW(monitor, ref info))
        {
            rect = default;
            return false;
        }

        var r = info.RcMonitor;
        rect = new MonitorRect(r.Left, r.Top, r.Right, r.Bottom);
        return true;
    }

    private static MonitorRect VirtualDesktop()
    {
        var screen = ScreenConfiguration.Snapshot();
        return new MonitorRect(screen.VirtualLeft, screen.VirtualTop, screen.VirtualRight, screen.VirtualBottom);
    }
}
