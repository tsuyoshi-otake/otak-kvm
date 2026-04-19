using System.Collections.Immutable;
using OtakKvm.Core;
using OtakKvm.Input.State;
using OtakKvm.Input.Switching;

namespace OtakKvm.Input.Tests;

public sealed class MachineSwitcherTests
{
    private static readonly MachineId SelfId = new(0x11111111u);
    private static readonly MachineId PeerRight = new(0x22222222u);
    private static readonly MachineId PeerBelow = new(0x33333333u);

    private static MachineMatrix BuildMatrix()
    {
        var slots = ImmutableDictionary.CreateBuilder<(int, int), MachineId>();
        slots[(0, 0)] = SelfId;
        slots[(1, 0)] = PeerRight;
        slots[(0, 1)] = PeerBelow;
        return new MachineMatrix(4, 4, slots.ToImmutable());
    }

    [Fact]
    public void OnEdgeHit_Right_SwitchesToRightPeer()
    {
        var ownership = new CursorOwnership(SelfId);
        var sent = new List<MachineFocusEvent>();
        var matrix = BuildMatrix();
        var switcher = new MachineSwitcher(
            ownership,
            matrixProvider: () => matrix,
            sendRemote: sent.Add,
            parkLocalCursor: _ => { });

        var hit = new EdgeHitInfo(
            MachineMatrix.Direction.Right,
            PixelX: 1919,
            PixelY: 540,
            Screen: new ScreenConfiguration(0, 0, 1920, 1080));

        var switched = switcher.OnEdgeHit(hit);

        Assert.True(switched);
        Assert.Equal(PeerRight, ownership.ActiveMachine);
        Assert.False(ownership.IsLocal);
        Assert.Single(sent);
        Assert.Equal(PeerRight, sent[0].Target);
    }

    [Fact]
    public void OnEdgeHit_NoNeighbour_DoesNotSwitch()
    {
        var ownership = new CursorOwnership(SelfId);
        var sent = new List<MachineFocusEvent>();
        var matrix = BuildMatrix();
        var switcher = new MachineSwitcher(
            ownership,
            matrixProvider: () => matrix,
            sendRemote: sent.Add,
            parkLocalCursor: _ => { });

        // Left edge but self is at (0,0) — no neighbour to the left.
        var hit = new EdgeHitInfo(
            MachineMatrix.Direction.Left,
            PixelX: 0,
            PixelY: 540,
            Screen: new ScreenConfiguration(0, 0, 1920, 1080));

        var switched = switcher.OnEdgeHit(hit);

        Assert.False(switched);
        Assert.Equal(SelfId, ownership.ActiveMachine);
        Assert.Empty(sent);
    }

    [Fact]
    public void SwitchToIndex_MapsToMatrixCells()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var sent = new List<MachineFocusEvent>();
        var switcher = new MachineSwitcher(
            ownership,
            matrixProvider: () => matrix,
            sendRemote: sent.Add,
            parkLocalCursor: _ => { });

        // Reading order: (0,0)=self [F1], (1,0)=PeerRight [F2], (0,1)=PeerBelow [F3]
        switcher.SwitchToIndex(1); // → PeerRight
        Assert.Equal(PeerRight, ownership.ActiveMachine);

        switcher.SwitchToIndex(0); // → self (reclaim)
        Assert.Equal(SelfId, ownership.ActiveMachine);
    }

    [Fact]
    public void ReturnLocal_RestoresSelfOwnership()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var switcher = new MachineSwitcher(
            ownership,
            matrixProvider: () => matrix,
            sendRemote: _ => { },
            parkLocalCursor: _ => { });

        switcher.SwitchToIndex(1); // PeerRight
        switcher.ReturnLocal();

        Assert.Equal(SelfId, ownership.ActiveMachine);
        Assert.True(ownership.IsLocal);
    }

    [Fact]
    public void EdgeHit_CalculatesEntryPointOnOppositeEdge()
    {
        var ownership = new CursorOwnership(SelfId);
        var sent = new List<MachineFocusEvent>();
        var matrix = BuildMatrix();
        var switcher = new MachineSwitcher(
            ownership,
            matrixProvider: () => matrix,
            sendRemote: sent.Add,
            parkLocalCursor: _ => { });

        // Right edge at mid-Y → entry on the LEFT side of target at same Y%
        var hit = new EdgeHitInfo(
            MachineMatrix.Direction.Right,
            PixelX: 1919,
            PixelY: 540,
            Screen: new ScreenConfiguration(0, 0, 1920, 1080));

        switcher.OnEdgeHit(hit);

        var focus = sent.Single();
        // EntryX should be near the left edge (500 of 65535)
        Assert.Equal(500, focus.EntryX);
        // EntryY should be ~half (540/1080 ≈ 32767)
        Assert.InRange(focus.EntryY, 32000, 33500);
    }
}
