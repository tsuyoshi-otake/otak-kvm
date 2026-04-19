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
            clock: () => DateTimeOffset.UnixEpoch);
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
            clock: () => DateTimeOffset.UnixEpoch);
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
            clock: () => DateTimeOffset.UnixEpoch);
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
            clock: () => now);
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
            clock: () => DateTimeOffset.UnixEpoch)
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
            clock: () => DateTimeOffset.UnixEpoch)
        {
            BlockAtCorners = true,
        };
        detector.EdgeHit += hits.Add;

        // Mid-height, left edge — not a corner
        detector.Observe(0, 500);

        Assert.Single(hits);
    }
}
