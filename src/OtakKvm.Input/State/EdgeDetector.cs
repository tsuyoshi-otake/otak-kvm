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
/// Rate-limited to at most one hit per 100ms so a held-edge cursor does
/// not fire a hundred switches. Corner avoidance (MWB's "Block mouse at
/// screen corners" option) hides the top-left/bottom-right corner areas
/// from edge detection so maximize/close buttons remain reachable.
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
    private DateTimeOffset _lastHit = DateTimeOffset.MinValue;

    public EdgeDetector(
        Func<ScreenConfiguration>? screenProvider = null,
        Func<DateTimeOffset>? clock = null)
    {
        _screenProvider = screenProvider ?? ScreenConfiguration.Snapshot;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>When true, corner pixels are excluded from edge detection.</summary>
    public bool BlockAtCorners { get; set; }

    public event Action<EdgeHitInfo>? EdgeHit;

    /// <summary>
    /// Feed a pixel-space mouse position. If the position is on the
    /// virtual-desktop boundary (modulo corner blocking + rate limit),
    /// <see cref="EdgeHit"/> fires.
    /// </summary>
    public void Observe(int pixelX, int pixelY)
    {
        var screen = _screenProvider();
        var dir = ClassifyEdge(pixelX, pixelY, screen);
        if (dir is null)
        {
            return;
        }

        if (BlockAtCorners && IsInCornerZone(pixelX, pixelY, screen))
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

    private static bool IsInCornerZone(int px, int py, ScreenConfiguration screen)
    {
        var nearLeft = px <= screen.VirtualLeft + CornerPixels;
        var nearRight = px >= screen.VirtualRight - 1 - CornerPixels;
        var nearTop = py <= screen.VirtualTop + CornerPixels;
        var nearBottom = py >= screen.VirtualBottom - 1 - CornerPixels;
        return (nearLeft && (nearTop || nearBottom))
            || (nearRight && (nearTop || nearBottom));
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
