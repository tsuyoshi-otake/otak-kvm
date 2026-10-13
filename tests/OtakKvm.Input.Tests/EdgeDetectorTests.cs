using OtakKvm.Core;
using OtakKvm.Input.State;

namespace OtakKvm.Input.Tests;

public sealed class EdgeDetectorTests
{
    private static ScreenConfiguration Screen1080p =>
        new(VirtualLeft: 0, VirtualTop: 0, VirtualWidth: 1920, VirtualHeight: 1080);

    [Fact]
    public void LeftEdge_Fires()
    {
        var hits = new List<EdgeHitInfo>();
        var detector = new EdgeDetector(
            screenProvider: () => Screen1080p,
            clock: () => DateTimeOffset.UnixEpoch,
            monitors: FixedMonitorLayout.Single(Screen1080p));
        detector.EdgeHit += hits.Add;

        detector.Observe(0, 500);

        Assert.Single(hits);
        Assert.Equal(MachineMatrix.Direction.Left, hits[0].Direction);
    }

    [Fact]
    public void RightEdge_Fires()
    {
        var hits = new List<EdgeHitInfo>();
        var detector = new EdgeDetector(
            screenProvider: () => Screen1080p,
            clock: () => DateTimeOffset.UnixEpoch,
            monitors: FixedMonitorLayout.Single(Screen1080p));
        detector.EdgeHit += hits.Add;

        detector.Observe(1919, 500);

        Assert.Single(hits);
        Assert.Equal(MachineMatrix.Direction.Right, hits[0].Direction);
    }

    [Fact]
    public void MiddleOfScreen_DoesNotFire()
    {
        var hits = new List<EdgeHitInfo>();
        var detector = new EdgeDetector(
            screenProvider: () => Screen1080p,
            clock: () => DateTimeOffset.UnixEpoch,
            monitors: FixedMonitorLayout.Single(Screen1080p));
        detector.EdgeHit += hits.Add;

        detector.Observe(500, 500);

        Assert.Empty(hits);
    }

    [Fact]
    public void RateLimited_SuppressesWithin100ms()
    {
        var hits = new List<EdgeHitInfo>();
        var now = DateTimeOffset.UnixEpoch;
        var detector = new EdgeDetector(
            screenProvider: () => Screen1080p,
            clock: () => now,
            monitors: FixedMonitorLayout.Single(Screen1080p));
        detector.EdgeHit += hits.Add;

        detector.Observe(0, 500);
        now += TimeSpan.FromMilliseconds(50);
        detector.Observe(0, 501);
        now += TimeSpan.FromMilliseconds(60);
        detector.Observe(0, 502);

        // First hit fires; second is within 100ms so suppressed; third is past.
        Assert.Equal(2, hits.Count);
    }

    [Fact]
    public void BlockAtCorners_SuppressesCornerHits()
    {
        var hits = new List<EdgeHitInfo>();
        var detector = new EdgeDetector(
            screenProvider: () => Screen1080p,
            clock: () => DateTimeOffset.UnixEpoch,
            monitors: FixedMonitorLayout.Single(Screen1080p))
        {
            BlockAtCorners = true,
        };
        detector.EdgeHit += hits.Add;

        // Top-left corner
        detector.Observe(0, 0);
        // Bottom-right corner
        detector.Observe(1919, 1079);

        Assert.Empty(hits);
    }

    [Fact]
    public void BlockAtCorners_NonCornerEdgeStillFires()
    {
        var hits = new List<EdgeHitInfo>();
        var detector = new EdgeDetector(
            screenProvider: () => Screen1080p,
            clock: () => DateTimeOffset.UnixEpoch,
            monitors: FixedMonitorLayout.Single(Screen1080p))
        {
            BlockAtCorners = true,
        };
        detector.EdgeHit += hits.Add;

        // Mid-height, left edge — not a corner
        detector.Observe(0, 500);

        Assert.Single(hits);
    }

    // #37: monitors in an L. A (primary) is 1920x1080 at the origin, B is
    // 1920x2160 to its right; the 3840x2160 virtual desktop has no monitor
    // below A, so its left and bottom edges there are no edges at all.
    private static ScreenConfiguration LScreen => new(0, 0, 3840, 2160);

    private static FixedMonitorLayout LLayout => new(
        new MonitorRect(0, 0, 1920, 1080),
        new MonitorRect(1920, 0, 3840, 2160));

    // #37: monitors in a step. A (primary) is 1920x1080 at the origin, B is
    // 1920x1080 to its right and 200 px lower.
    private static ScreenConfiguration StepScreen => new(0, 0, 3840, 1280);

    private static FixedMonitorLayout StepLayout => new(
        new MonitorRect(0, 0, 1920, 1080),
        new MonitorRect(1920, 200, 3840, 1280));

    // The clock reads a second later every time, so throttling never hides a hit.
    private static (EdgeDetector Detector, List<EdgeHitInfo> Hits) NewDetector(
        ScreenConfiguration screen, IMonitorLayout monitors, bool blockAtCorners = false)
    {
        var hits = new List<EdgeHitInfo>();
        var now = DateTimeOffset.UnixEpoch;
        var detector = new EdgeDetector(
            screenProvider: () => screen,
            clock: () => now += TimeSpan.FromSeconds(1),
            monitors: monitors)
        {
            BlockAtCorners = blockAtCorners,
        };
        detector.EdgeHit += hits.Add;
        return (detector, hits);
    }

    [Theory]
    [InlineData(0, 1500)]      // left edge of the virtual desktop, below A
    [InlineData(1000, 2159)]   // bottom edge, below A
    [InlineData(-3, 1083)]     // the hook's point past the left edge, below A
    public void LShape_AnEdgeWithNoMonitorOnIt_DoesNotFire(int x, int y)
    {
        var (detector, hits) = NewDetector(LScreen, LLayout);

        detector.Observe(x, y);

        hits.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(0, 500, MachineMatrix.Direction.Left)]
    [InlineData(-3, 500, MachineMatrix.Direction.Left)]
    [InlineData(-3, -2, MachineMatrix.Direction.Left)]      // past the top-left corner of A
    [InlineData(4000, -3, MachineMatrix.Direction.Right)]   // past the top-right corner of B
    [InlineData(1000, 0, MachineMatrix.Direction.Up)]
    [InlineData(2500, 2159, MachineMatrix.Direction.Down)]
    [InlineData(3839, 1500, MachineMatrix.Direction.Right)]
    public void LShape_AnEdgeWithAMonitorOnIt_Fires(int x, int y, MachineMatrix.Direction expected)
    {
        var (detector, hits) = NewDetector(LScreen, LLayout);

        detector.Observe(x, y);

        var hit = hits.ShouldHaveSingleItem();
        hit.Direction.ShouldBe(expected);
        (hit.PixelX, hit.PixelY).ShouldBe((x, y));
    }

    [Fact]
    public void Step_TheEdgesBesideTheStep_DoNotFire()
    {
        var (detector, hits) = NewDetector(StepScreen, StepLayout);

        detector.Observe(3839, 100);   // right edge, above B
        detector.Observe(0, 1200);     // left edge, below A

        hits.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(0, 1076)]      // 3 px from the bottom row of A, the monitor on the left edge
    [InlineData(3839, 203)]    // 3 px from the top row of B, the monitor on the right edge
    public void Step_BlockAtCorners_UsesTheCornersOfTheMonitorOnTheEdge(int x, int y)
    {
        var (detector, hits) = NewDetector(StepScreen, StepLayout, blockAtCorners: true);

        detector.Observe(x, y);

        hits.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(0, 700, MachineMatrix.Direction.Left)]
    [InlineData(0, 1075, MachineMatrix.Direction.Left)]
    [InlineData(3839, 204, MachineMatrix.Direction.Right)]
    [InlineData(3839, 1000, MachineMatrix.Direction.Right)]
    public void Step_BlockAtCorners_StillFiresAlongTheRestOfTheMonitorsSide(int x, int y, MachineMatrix.Direction expected)
    {
        var (detector, hits) = NewDetector(StepScreen, StepLayout, blockAtCorners: true);

        detector.Observe(x, y);

        hits.ShouldHaveSingleItem().Direction.ShouldBe(expected);
    }
}
