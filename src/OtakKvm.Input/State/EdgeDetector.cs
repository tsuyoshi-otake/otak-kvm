using OtakKvm.Core;

namespace OtakKvm.Input.State;

/// <summary>
/// Observes mouse-move coordinates and raises <see cref="EdgeHit"/> when
/// the cursor reaches a virtual-desktop boundary. Mirrors MWB's
/// <c>MachineStuff.MoveToMyNeighbourIfNeeded</c>
/// (<c>Core/MachineStuff.cs:203-283</c>) but emits events instead of
/// directly switching — the <see cref="Switching.MachineSwitcher"/>
/// decides whether to honour the hit.
/// </summary>
/// <remarks>
/// <para>
/// The edges are the virtual desktop's, but only where a monitor reaches
/// them (#37): with monitors of different sizes, or placed in an L or a
/// step, part of the bounding box's edge has no monitor behind it, and a
/// point there (the hook can report one just past a monitor's corner) is
/// not a hit.
/// </para>
/// <para>
/// Rate-limited to at most one hit per 100ms so a held-edge cursor does
/// not fire a hundred switches. Corner avoidance (MWB's "Block mouse at
/// screen corners" option) hides the corners of the monitor on the edge
/// from edge detection so maximize/close buttons remain reachable.
/// </para>
/// </remarks>
public sealed class EdgeDetector
{
    /// <summary>
    /// Minimum gap between successive hits in the same direction. Matches
    /// MWB's 100ms throttle.
    /// </summary>
    public static readonly TimeSpan MinHitInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Pixel distance from a corner that counts as "in the corner" when
    /// <see cref="BlockAtCorners"/> is enabled. MWB uses 3.
    /// </summary>
    public const int CornerPixels = 3;

    private readonly Func<ScreenConfiguration> _screenProvider;
    private readonly Func<DateTimeOffset> _clock;
    private readonly IMonitorLayout _monitors;
    private DateTimeOffset _lastHit = DateTimeOffset.MinValue;

    /// <param name="screenProvider">Virtual-desktop snapshot source; defaults to the live screen.</param>
    /// <param name="clock">Clock for the rate limit; defaults to the system clock.</param>
    /// <param name="monitors">Where the monitors are; defaults to <see cref="Win32MonitorLayout"/>.</param>
    public EdgeDetector(
        Func<ScreenConfiguration>? screenProvider = null,
        Func<DateTimeOffset>? clock = null,
        IMonitorLayout? monitors = null)
    {
        _screenProvider = screenProvider ?? ScreenConfiguration.Snapshot;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _monitors = monitors ?? Win32MonitorLayout.Instance;
    }

    /// <summary>When true, corner pixels are excluded from edge detection.</summary>
    public bool BlockAtCorners { get; set; }

    public event Action<EdgeHitInfo>? EdgeHit;

    /// <summary>
    /// Feed a pixel-space mouse position. If the position is on the
    /// virtual-desktop boundary where a monitor reaches it (modulo corner
    /// blocking + rate limit), <see cref="EdgeHit"/> fires.
    /// </summary>
    public void Observe(int pixelX, int pixelY)
    {
        var screen = _screenProvider();
        var dir = ClassifyEdge(pixelX, pixelY, screen);
        if (dir is null)
        {
            return;
        }

        if (MonitorOnEdge(dir.Value, pixelX, pixelY, screen) is not { } monitor)
        {
            return;
        }

        if (BlockAtCorners && IsInCornerZone(dir.Value, pixelX, pixelY, monitor))
        {
            return;
        }

        var now = _clock();
        if (now - _lastHit < MinHitInterval)
        {
            return;
        }

        _lastHit = now;
        EdgeHit?.Invoke(new EdgeHitInfo(dir.Value, pixelX, pixelY, screen));
    }

    private static MachineMatrix.Direction? ClassifyEdge(int px, int py, ScreenConfiguration screen)
    {
        if (px <= screen.VirtualLeft)
        {
            return MachineMatrix.Direction.Left;
        }

        if (px >= screen.VirtualRight - 1)
        {
            return MachineMatrix.Direction.Right;
        }

        if (py <= screen.VirtualTop)
        {
            return MachineMatrix.Direction.Up;
        }

        if (py >= screen.VirtualBottom - 1)
        {
            return MachineMatrix.Direction.Down;
        }

        return null;
    }

    // The monitor at the point moved onto the virtual-desktop edge it hit
    // (the hook's point can lie past the edge); none = no monitor there.
    // ClassifyEdge tries left and right first, so for up and down px is
    // already inside the virtual desktop.
    private MonitorRect? MonitorOnEdge(MachineMatrix.Direction dir, int px, int py, ScreenConfiguration screen)
    {
        var y = Math.Clamp(py, screen.VirtualTop, Math.Max(screen.VirtualTop, screen.VirtualBottom - 1));
        return dir switch
        {
            MachineMatrix.Direction.Left => _monitors.MonitorAt(screen.VirtualLeft, y),
            MachineMatrix.Direction.Right => _monitors.MonitorAt(screen.VirtualRight - 1, y),
            MachineMatrix.Direction.Up => _monitors.MonitorAt(px, screen.VirtualTop),
            _ => _monitors.MonitorAt(px, screen.VirtualBottom - 1),
        };
    }

    // Within CornerPixels of either end of the monitor's side on that edge.
    private static bool IsInCornerZone(MachineMatrix.Direction dir, int px, int py, MonitorRect monitor)
    {
        var (along, start, end) = dir is MachineMatrix.Direction.Left or MachineMatrix.Direction.Right
            ? (py, monitor.Top, monitor.Bottom)
            : (px, monitor.Left, monitor.Right);
        return along <= start + CornerPixels || along >= end - 1 - CornerPixels;
    }
}

/// <summary>
/// Details of a single edge hit. Pixel coordinates are the raw cursor
/// position; <see cref="Screen"/> is the virtual-desktop snapshot at the
/// moment of the hit so receivers can project the entry point without a
/// second <c>GetSystemMetrics</c> call.
/// </summary>
public readonly record struct EdgeHitInfo(
    MachineMatrix.Direction Direction,
    int PixelX,
    int PixelY,
    ScreenConfiguration Screen);
