using OtakKvm.Input.State;

namespace OtakKvm.Input.Tests;

/// <summary>
/// Monitors at fixed rectangles, the first one primary: an L or a step
/// without the real display (#37).
/// </summary>
internal sealed class FixedMonitorLayout : IMonitorLayout
{
    private readonly MonitorRect[] _monitors;

    public FixedMonitorLayout(params MonitorRect[] monitors)
    {
        if (monitors.Length == 0)
        {
            throw new ArgumentException("At least one monitor.", nameof(monitors));
        }

        _monitors = monitors;
    }

    public MonitorRect Primary => _monitors[0];

    /// <summary>One monitor covering the whole virtual desktop.</summary>
    public static FixedMonitorLayout Single(ScreenConfiguration screen) =>
        new(new MonitorRect(screen.VirtualLeft, screen.VirtualTop, screen.VirtualRight, screen.VirtualBottom));

    public MonitorRect? MonitorAt(int x, int y)
    {
        foreach (var monitor in _monitors)
        {
            if (monitor.Contains(x, y))
            {
                return monitor;
            }
        }

        return null;
    }

    public MonitorRect NearestTo(int x, int y) =>
        MonitorAt(x, y) ?? _monitors.MinBy(m => DistanceSquared(m, x, y));

    private static long DistanceSquared(MonitorRect m, int x, int y)
    {
        long dx = x < m.Left ? m.Left - x : x >= m.Right ? x - (m.Right - 1) : 0;
        long dy = y < m.Top ? m.Top - y : y >= m.Bottom ? y - (m.Bottom - 1) : 0;
        return (dx * dx) + (dy * dy);
    }
}
