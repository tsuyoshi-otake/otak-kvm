using OtakKvm.Core;
using OtakKvm.Input.Injection;
using OtakKvm.Input.State;

namespace OtakKvm.Input.Tests;

public sealed class RemotePointerAccumulatorTests
{
    private const int Max = CoordinateMapper.NormalizedMax;

    [Fact]
    public void StartsAtCenter()
    {
        new RemotePointerAccumulator().Position.ShouldBe((Max / 2, Max / 2));
    }

    [Fact]
    public void MoveInsideScreen_ReportsNoEdge()
    {
        var acc = new RemotePointerAccumulator();

        var move = acc.Apply(-1000, 2000);

        move.ShouldBe(new RemoteMove(Max / 2 - 1000, Max / 2 + 2000, null));
    }

    [Theory]
    [InlineData(-70000, 0, MachineMatrix.Direction.Left, 0, Max / 2)]
    [InlineData(70000, 0, MachineMatrix.Direction.Right, Max, Max / 2)]
    [InlineData(0, -70000, MachineMatrix.Direction.Up, Max / 2, 0)]
    [InlineData(0, 70000, MachineMatrix.Direction.Down, Max / 2, Max)]
    public void MoveOutwardOntoBoundary_ReportsThatEdgeAndClamps(
        int dx, int dy, MachineMatrix.Direction edge, int x, int y)
    {
        var acc = new RemotePointerAccumulator();

        var move = acc.Apply(dx, dy);

        move.ShouldBe(new RemoteMove(x, y, edge));
        acc.Position.ShouldBe((x, y));
    }

    [Fact]
    public void MoveInwardFromBoundary_ReportsNoEdge()
    {
        var acc = new RemotePointerAccumulator();
        acc.Reset(0, 100);

        acc.Apply(5, 0).EdgePush.ShouldBeNull();
    }

    [Fact]
    public void SlidingAlongBoundary_ReportsNoEdge()
    {
        var acc = new RemotePointerAccumulator();
        acc.Reset(0, 100);

        // Pure vertical move while parked on the left edge.
        acc.Apply(0, 50).EdgePush.ShouldBeNull();
    }

    [Fact]
    public void DiagonalPushIntoCorner_PrefersHorizontalEdge()
    {
        var acc = new RemotePointerAccumulator();
        acc.Reset(0, 0);

        acc.Apply(-1, -1).EdgePush.ShouldBe(MachineMatrix.Direction.Left);
    }

    [Fact]
    public void Reset_ClampsToScreen()
    {
        var acc = new RemotePointerAccumulator();

        acc.Reset(-5, Max + 5);

        acc.Position.ShouldBe((0, Max));
    }
}
