using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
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

    private static readonly MachineId PeerFarRight = new(0x44444444u);
    private static readonly ScreenConfiguration Screen1080 = new(0, 0, 1920, 1080);

    private static EdgeHitInfo RightEdgeHit() =>
        new(MachineMatrix.Direction.Right, PixelX: 1919, PixelY: 540, Screen: Screen1080);

    private static MachineMatrix BuildRow() => BuildMatrix().WithSlot(2, 0, PeerFarRight);

    [Fact]
    public void OnEdgeHit_UnreachableNeighbour_IsRefused()
    {
        var ownership = new CursorOwnership(SelfId);
        var sent = new List<MachineFocusEvent>();
        var matrix = BuildMatrix();
        var switcher = new MachineSwitcher(
            ownership, () => matrix, sent.Add, _ => { }, isReachable: _ => false);

        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeFalse();

        ownership.ActiveMachine.ShouldBe(SelfId);
        sent.ShouldBeEmpty();
    }

    [Fact]
    public void SwitchToIndex_UnreachablePeer_IsRefusedButSelfStillWorks()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var reachable = new HashSet<MachineId> { PeerRight };
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { }, isReachable: reachable.Contains);

        switcher.SwitchToIndex(2).ShouldBeFalse(); // PeerBelow: no session
        ownership.ActiveMachine.ShouldBe(SelfId);

        switcher.SwitchToIndex(1).ShouldBeTrue();  // PeerRight: live
        switcher.SwitchToIndex(0).ShouldBeTrue();  // self: always allowed
        ownership.ActiveMachine.ShouldBe(SelfId);
    }

    [Fact]
    public void SessionDroppingBetweenCheckAndSwitch_EndsBackOnLocal()
    {
        // Reachable for the edge walk and at the gate, gone by the
        // post-commit re-check: the PeerDetached handler already ran
        // against the old owner, so the switcher itself must bring control
        // home.
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var checks = 0;
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { }, isReachable: _ => ++checks <= 2);

        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeFalse();

        ownership.ActiveMachine.ShouldBe(SelfId);
        checks.ShouldBe(3);
    }

    [Fact]
    public void OnEdgeHit_RaisesRemoteEnteredWithEntryPoint()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var switcher = new MachineSwitcher(ownership, () => matrix, _ => { }, _ => { });
        var entered = new List<(MachineId Id, (int X, int Y) Entry)>();
        switcher.RemoteEntered += (id, entry) => entered.Add((id, entry));

        switcher.OnEdgeHit(RightEdgeHit());

        var (id, entry) = entered.ShouldHaveSingleItem();
        id.ShouldBe(PeerRight);
        entry.X.ShouldBe(500);
        entry.Y.ShouldBeInRange(32000, 33500);
    }

    [Fact]
    public void OnRemoteEdgeHit_TowardSelf_ReturnsLocalOntoFacingEdge()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var parked = new List<(int x, int y)>();
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, parked.Add, screenProvider: () => Screen1080,
            monitors: FixedMonitorLayout.Single(Screen1080));
        switcher.OnEdgeHit(RightEdgeHit());
        parked.Clear();

        // PeerRight sits right of self: leaving it to the left comes home
        // through self's right edge, at the same relative height.
        switcher.OnRemoteEdgeHit(MachineMatrix.Direction.Left, perpendicular: 65535 / 4).ShouldBeTrue();

        ownership.ActiveMachine.ShouldBe(SelfId);
        var (x, y) = parked.ShouldHaveSingleItem();
        x.ShouldBe(1919 - MachineSwitcher.LocalEntryInsetPx);
        y.ShouldBeInRange(268, 271);
    }

    [Fact]
    public void OnRemoteEdgeHit_TowardSelf_ReturnsLocal_WhenReachabilityKnowsOnlyPeers()
    {
        // The service asks the router, which has sessions for peers only, so
        // this machine is never "reachable"; the edge must still lead home.
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { },
            isReachable: id => id != SelfId, screenProvider: () => Screen1080,
            monitors: FixedMonitorLayout.Single(Screen1080));
        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeTrue();

        switcher.OnRemoteEdgeHit(MachineMatrix.Direction.Left, perpendicular: 65535 / 4).ShouldBeTrue();

        ownership.ActiveMachine.ShouldBe(SelfId);
    }

    [Fact]
    public void OnRemoteEdgeHit_TowardAnotherLivePeer_SwitchesWithEntryOnOppositeEdge()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildRow();
        var sent = new List<MachineFocusEvent>();
        var switcher = new MachineSwitcher(ownership, () => matrix, sent.Add, _ => { });
        switcher.OnEdgeHit(RightEdgeHit());
        sent.Clear();

        switcher.OnRemoteEdgeHit(MachineMatrix.Direction.Right, perpendicular: 1234).ShouldBeTrue();

        ownership.ActiveMachine.ShouldBe(PeerFarRight);
        var focus = sent.ShouldHaveSingleItem();
        (focus.Target, focus.EntryX, focus.EntryY).ShouldBe((PeerFarRight, 500, 1234));
    }

    [Fact]
    public void OnRemoteEdgeHit_TowardUnreachablePeer_Stays()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildRow();
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { }, isReachable: id => id == PeerRight);
        switcher.OnEdgeHit(RightEdgeHit());

        switcher.OnRemoteEdgeHit(MachineMatrix.Direction.Right, 1234).ShouldBeFalse();

        ownership.ActiveMachine.ShouldBe(PeerRight);
    }

    [Fact]
    public void OnEdgeHit_PassesOverAPeerWithoutASession_ToTheLivePeerBehindIt()
    {
        // #11: PeerRight is the slot of a PC that is offline (or came back
        // under a new id); it must not hide PeerFarRight.
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildRow();
        var sent = new List<MachineFocusEvent>();
        var switcher = new MachineSwitcher(
            ownership, () => matrix, sent.Add, _ => { }, isReachable: id => id != PeerRight);

        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeTrue();

        ownership.ActiveMachine.ShouldBe(PeerFarRight);
        sent.ShouldHaveSingleItem().Target.ShouldBe(PeerFarRight);
    }

    [Fact]
    public void OnEdgeHit_PassesOverAnEmptySlot()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildRow().WithoutSlot(1, 0);
        var switcher = new MachineSwitcher(ownership, () => matrix, _ => { }, _ => { });

        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeTrue();

        ownership.ActiveMachine.ShouldBe(PeerFarRight);
    }

    [Fact]
    public void OnRemoteEdgeHit_PassesOverAPeerWithoutASession_BackToSelf()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildRow();
        var parked = new List<(int x, int y)>();
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, parked.Add,
            isReachable: id => id != PeerRight, screenProvider: () => Screen1080,
            monitors: FixedMonitorLayout.Single(Screen1080));
        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeTrue();
        parked.Clear();

        switcher.OnRemoteEdgeHit(MachineMatrix.Direction.Left, perpendicular: 65535 / 2).ShouldBeTrue();

        ownership.ActiveMachine.ShouldBe(SelfId);
        parked.ShouldHaveSingleItem().x.ShouldBe(1919 - MachineSwitcher.LocalEntryInsetPx);
    }

    [Fact]
    public void OnRemoteEdgeHit_NoNeighbour_Stays()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var switcher = new MachineSwitcher(ownership, () => matrix, _ => { }, _ => { });
        switcher.OnEdgeHit(RightEdgeHit());

        switcher.OnRemoteEdgeHit(MachineMatrix.Direction.Up, 100).ShouldBeFalse();

        ownership.ActiveMachine.ShouldBe(PeerRight);
    }

    [Fact]
    public void OnRemoteEdgeHit_WhileLocal_IsIgnored()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var switcher = new MachineSwitcher(ownership, () => matrix, _ => { }, _ => { });

        switcher.OnRemoteEdgeHit(MachineMatrix.Direction.Right, 100).ShouldBeFalse();

        ownership.ActiveMachine.ShouldBe(SelfId);
    }

    [Fact]
    public void OnRemoteEdgeHit_EasyMouseDisabled_Stays()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var mode = EasyMouseMode.Enable;
        var easyMouse = new EasyMouseState(new OtakKvm.Input.Hotkeys.ModifierState(), () => mode);
        var switcher = new MachineSwitcher(ownership, () => matrix, _ => { }, _ => { }, easyMouse: easyMouse);
        switcher.OnEdgeHit(RightEdgeHit());
        mode = EasyMouseMode.Disable;

        switcher.OnRemoteEdgeHit(MachineMatrix.Direction.Left, 100).ShouldBeFalse();

        ownership.ActiveMachine.ShouldBe(PeerRight);
    }

    // #37: the local monitors in an L. A (primary) is 1920x2160 at the
    // origin, B is 1920x1080 to its right, top-aligned. The center of the
    // 3840x2160 bounding box (1920,1080) is on no monitor.
    private static readonly ScreenConfiguration LScreen = new(0, 0, 3840, 2160);

    private static readonly FixedMonitorLayout LLayout = new(
        new MonitorRect(0, 0, 1920, 2160),
        new MonitorRect(1920, 0, 3840, 1080));

    [Fact]
    public void SwitchingAway_ParksTheCursorAtThePrimaryMonitorsCenter()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var parked = new List<(int x, int y)>();
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, parked.Add,
            screenProvider: () => LScreen, monitors: LLayout);

        switcher.OnEdgeHit(new EdgeHitInfo(MachineMatrix.Direction.Right, 3839, 500, LScreen)).ShouldBeTrue();

        parked.ShouldHaveSingleItem().ShouldBe((960, 1080));
    }

    [Theory]
    [InlineData(65535 / 4, 3829, 539)]   // B is on the right edge there
    [InlineData(49151, 3829, 1069)]      // nothing is: the bottom of B, the nearest monitor
    [InlineData(65535, 3829, 1069)]
    [InlineData(0, 3829, 10)]            // the corner of B, inset along the edge too
    public void ComingHome_LandsInsideTheMonitorNearestTheEntry(int perpendicular, int expectedX, int expectedY)
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var parked = new List<(int x, int y)>();
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, parked.Add,
            screenProvider: () => LScreen, monitors: LLayout);
        switcher.OnEdgeHit(new EdgeHitInfo(MachineMatrix.Direction.Right, 3839, 500, LScreen)).ShouldBeTrue();
        parked.Clear();

        switcher.OnRemoteEdgeHit(MachineMatrix.Direction.Left, perpendicular).ShouldBeTrue();

        ownership.ActiveMachine.ShouldBe(SelfId);
        parked.ShouldHaveSingleItem().ShouldBe((expectedX, expectedY));
    }

    [Fact]
    public void OnEdgeHit_WhileAButtonIsHeldHere_IsRefusedAsADrag()
    {
        // #37: switching would release the button here and drop whatever
        // is being dragged at the edge.
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var sent = new List<MachineFocusEvent>();
        var log = new DiagnosticLogCapture<MachineSwitcher>();
        var held = true;
        var switcher = new MachineSwitcher(
            ownership, () => matrix, sent.Add, _ => { }, logger: log,
            isButtonHeld: id => held && id == SelfId);

        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeFalse();

        ownership.ActiveMachine.ShouldBe(SelfId);
        sent.ShouldBeEmpty();
        switcher.RefusedAttempts.ShouldBe(1);
        var refusal = log.WithId(KvmLogEvents.SwitchRefused.Id).ShouldHaveSingleItem();
        refusal.Level.ShouldBe(LogLevel.Debug);
        refusal.Prop<object>("Reason").ToString().ShouldBe("MouseButtonHeld");
        refusal.Prop<object>("Trigger").ToString().ShouldBe("Edge");
        refusal.Prop<MachineId>("Target").ShouldBe(PeerRight);

        held = false;   // the button came up: the next push crosses
        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeTrue();
        ownership.ActiveMachine.ShouldBe(PeerRight);
    }

    [Fact]
    public void OnRemoteEdgeHit_WhileAButtonIsHeldOnTheActivePeer_IsRefusedAsADrag()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var parked = new List<(int x, int y)>();
        var log = new DiagnosticLogCapture<MachineSwitcher>();
        var heldOn = MachineId.None;
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, parked.Add, logger: log,
            screenProvider: () => Screen1080, monitors: FixedMonitorLayout.Single(Screen1080),
            isButtonHeld: id => id == heldOn);
        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeTrue();
        parked.Clear();
        heldOn = PeerRight;   // dragging something on the peer to its left edge

        switcher.OnRemoteEdgeHit(MachineMatrix.Direction.Left, perpendicular: 1234).ShouldBeFalse();

        ownership.ActiveMachine.ShouldBe(PeerRight);
        parked.ShouldBeEmpty();
        switcher.RefusedAttempts.ShouldBe(1);
        var refusal = log.WithId(KvmLogEvents.SwitchRefused.Id).ShouldHaveSingleItem();
        refusal.Level.ShouldBe(LogLevel.Debug);
        refusal.Prop<object>("Reason").ToString().ShouldBe("MouseButtonHeld");
        refusal.Prop<object>("Trigger").ToString().ShouldBe("RemoteEdge");
        refusal.Prop<MachineId>("Target").ShouldBe(SelfId);
    }

    [Fact]
    public void AButtonHeldOnAMachineThatDoesNotOwnTheInput_DoesNotBlockTheEdge()
    {
        // Only the machine that owns the input can be dragging across the edge.
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var heldOn = PeerRight;
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { }, isButtonHeld: id => id == heldOn);

        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeTrue();
        ownership.ActiveMachine.ShouldBe(PeerRight);

        heldOn = SelfId;
        switcher.OnRemoteEdgeHit(MachineMatrix.Direction.Left, perpendicular: 1234).ShouldBeTrue();

        ownership.ActiveMachine.ShouldBe(SelfId);
        switcher.RefusedAttempts.ShouldBe(0);
    }
}
