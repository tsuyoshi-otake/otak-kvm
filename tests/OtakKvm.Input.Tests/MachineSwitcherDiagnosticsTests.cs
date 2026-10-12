using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.State;
using OtakKvm.Input.Switching;

namespace OtakKvm.Input.Tests;

/// <summary>
/// What the switcher logs and counts: refusal dedupe, causes on ownership
/// changes, the revert warning and the remote edge push line.
/// </summary>
public sealed class MachineSwitcherDiagnosticsTests
{
    private static readonly MachineId SelfId = new(0x11111111u);
    private static readonly MachineId PeerRight = new(0x22222222u);
    private static readonly MachineId PeerBelow = new(0x33333333u);
    private static readonly ScreenConfiguration Screen = new(0, 0, 1920, 1080);
    private static readonly TimeSpan Window = PacketRouter.DefaultLogWindow;

    private static MachineMatrix Matrix()
    {
        var slots = ImmutableDictionary.CreateBuilder<(int, int), MachineId>();
        slots[(0, 0)] = SelfId;
        slots[(1, 0)] = PeerRight;
        slots[(0, 1)] = PeerBelow;
        return new MachineMatrix(4, 4, slots.ToImmutable());
    }

    private sealed record Rig(
        MachineSwitcher Switcher,
        CursorOwnership Ownership,
        DiagnosticLogCapture<MachineSwitcher> Log,
        DiagnosticManualClock Clock);

    private static Rig NewRig(
        Func<MachineId, bool>? isReachable = null, LogLevel level = LogLevel.Trace, MachineMatrix? matrix = null)
    {
        var ownership = new CursorOwnership(SelfId);
        var log = new DiagnosticLogCapture<MachineSwitcher>(level);
        var clock = new DiagnosticManualClock();
        matrix ??= Matrix();
        var switcher = new MachineSwitcher(
            ownership,
            () => matrix,
            sendRemote: _ => { },
            parkLocalCursor: _ => { },
            logger: log,
            isReachable: isReachable,
            screenProvider: () => Screen,
            timeProvider: clock);
        return new Rig(switcher, ownership, log, clock);
    }

    private static EdgeHitInfo Hit(MachineMatrix.Direction direction) =>
        new(direction, PixelX: 1919, PixelY: 540, Screen: Screen);

    [Fact]
    public void RefusalToAnUnreachablePeer_IsLoggedOnceAtInformationAndCounted()
    {
        var rig = NewRig(isReachable: _ => false);

        for (var i = 0; i < 20; i++)
        {
            rig.Switcher.SwitchToIndex(1).ShouldBeFalse();
        }

        rig.Ownership.ActiveMachine.ShouldBe(SelfId);
        rig.Switcher.RefusedAttempts.ShouldBe(20);
        var refusal = rig.Log.WithId(KvmLogEvents.SwitchRefused.Id).ShouldHaveSingleItem();
        refusal.Level.ShouldBe(LogLevel.Information);
        refusal.Prop<MachineId>("Target").ShouldBe(PeerRight);
        refusal.Prop<SwitchTrigger>("Trigger").ShouldBe(SwitchTrigger.Hotkey);
        refusal.Prop<object>("Reason").ToString().ShouldBe("NoLiveSession");
        refusal.Prop<long>("Suppressed").ShouldBe(0);
    }

    [Fact]
    public void ForcedFlush_ReportsTheRefusalsTheDedupeSwallowed()
    {
        var rig = NewRig(isReachable: _ => false);
        for (var i = 0; i < 20; i++)
        {
            rig.Switcher.SwitchToIndex(1);
        }

        rig.Switcher.FlushSuppressedLogs();
        rig.Log.WithId(KvmLogEvents.SwitchRefusalsSuppressed.Id).ShouldBeEmpty();

        rig.Switcher.FlushSuppressedLogs(force: true);

        var summary = rig.Log.WithId(KvmLogEvents.SwitchRefusalsSuppressed.Id).ShouldHaveSingleItem();
        summary.Prop<long>("Suppressed").ShouldBe(19);
        summary.Prop<MachineId>("Target").ShouldBe(PeerRight);
    }

    [Fact]
    public void RefusalAfterTheWindow_ReportsTheEarlierOnesInTheSameLine()
    {
        var rig = NewRig(isReachable: _ => false);
        for (var i = 0; i < 4; i++)
        {
            rig.Switcher.SwitchToIndex(1);
        }

        rig.Clock.Advance(Window);
        rig.Switcher.SwitchToIndex(1);

        var refusals = rig.Log.WithId(KvmLogEvents.SwitchRefused.Id);
        refusals.Count.ShouldBe(2);
        refusals[1].Prop<long>("Suppressed").ShouldBe(3);
    }

    [Fact]
    public void RefusalsToDifferentTargets_AreDedupedIndependently()
    {
        var rig = NewRig(isReachable: _ => false);

        rig.Switcher.SwitchToIndex(1);
        rig.Switcher.SwitchToIndex(2);
        rig.Switcher.SwitchToIndex(1);
        rig.Switcher.SwitchToIndex(2);

        rig.Log.WithId(KvmLogEvents.SwitchRefused.Id).Select(e => e.Prop<MachineId>("Target"))
            .ShouldBe([PeerRight, PeerBelow], ignoreOrder: true);
    }

    [Fact]
    public void CommittedSwitch_EndsTheStreakAndReportsTheSwallowedRefusals()
    {
        var reachable = false;
        var rig = NewRig(isReachable: _ => reachable);
        for (var i = 0; i < 5; i++)
        {
            rig.Switcher.SwitchToIndex(1);
        }

        reachable = true;
        rig.Switcher.SwitchToIndex(1).ShouldBeTrue();

        rig.Log.WithId(KvmLogEvents.SwitchRefusalsSuppressed.Id).ShouldHaveSingleItem()
            .Prop<long>("Suppressed").ShouldBe(4);
        rig.Switcher.CommittedSwitches.ShouldBe(1);
        var decision = rig.Log.WithId(KvmLogEvents.SwitchDecision.Id).ShouldHaveSingleItem();
        decision.Level.ShouldBe(LogLevel.Information);
        decision.Prop<string>("Result").ShouldBe("Committed");
        decision.Prop<MachineId>("Target").ShouldBe(PeerRight);
        decision.Prop<MachineId>("Previous").ShouldBe(SelfId);
    }

    [Fact]
    public void ScreenEdgeWithoutANeighbour_IsRefusedAtDebugNotInformation()
    {
        var rig = NewRig();

        for (var i = 0; i < 3; i++)
        {
            rig.Switcher.OnEdgeHit(Hit(MachineMatrix.Direction.Left)).ShouldBeFalse();
        }

        var refusal = rig.Log.WithId(KvmLogEvents.SwitchRefused.Id).ShouldHaveSingleItem();
        refusal.Level.ShouldBe(LogLevel.Debug);
        refusal.Prop<object>("Reason").ToString().ShouldBe("NoNeighbour");
        refusal.Prop<SwitchTrigger>("Trigger").ShouldBe(SwitchTrigger.Edge);
        rig.Switcher.RefusedAttempts.ShouldBe(3);
    }

    [Fact]
    public void ScreenEdgeWithOnlyOfflinePeersBeyond_IsRefusedAtDebug_NamingTheNearest()
    {
        // #11: a PC beyond an edge that is asleep is normal operation, not a
        // fault; the line still says which machine the cursor would reach.
        var rig = NewRig(isReachable: _ => false);

        for (var i = 0; i < 3; i++)
        {
            rig.Switcher.OnEdgeHit(Hit(MachineMatrix.Direction.Right)).ShouldBeFalse();
        }

        var refusal = rig.Log.WithId(KvmLogEvents.SwitchRefused.Id).ShouldHaveSingleItem();
        refusal.Level.ShouldBe(LogLevel.Debug);
        refusal.Prop<object>("Reason").ToString().ShouldBe("NoLiveNeighbour");
        refusal.Prop<MachineId>("Target").ShouldBe(PeerRight);
        refusal.Prop<SwitchTrigger>("Trigger").ShouldBe(SwitchTrigger.Edge);
        rig.Switcher.RefusedAttempts.ShouldBe(3);
        rig.Ownership.ActiveMachine.ShouldBe(SelfId);
    }

    [Fact]
    public void RemoteEdgeWithOnlyOfflinePeersBeyond_IsRefusedAtDebug_NamingTheNearest()
    {
        var peerFar = new MachineId(0x44444444u);
        var rig = NewRig(isReachable: id => id != peerFar, matrix: Matrix().WithSlot(2, 0, peerFar));
        rig.Switcher.OnEdgeHit(Hit(MachineMatrix.Direction.Right)).ShouldBeTrue();

        rig.Switcher.OnRemoteEdgeHit(MachineMatrix.Direction.Right, 100).ShouldBeFalse();

        var refusal = rig.Log.WithId(KvmLogEvents.SwitchRefused.Id).ShouldHaveSingleItem();
        refusal.Level.ShouldBe(LogLevel.Debug);
        refusal.Prop<object>("Reason").ToString().ShouldBe("NoLiveNeighbour");
        refusal.Prop<MachineId>("Target").ShouldBe(peerFar);
        refusal.Prop<SwitchTrigger>("Trigger").ShouldBe(SwitchTrigger.RemoteEdge);
        rig.Ownership.ActiveMachine.ShouldBe(PeerRight);
    }

    [Fact]
    public void OwnershipChange_NamesFromToAndCauseForEveryTrigger()
    {
        var rig = NewRig();

        rig.Switcher.OnEdgeHit(Hit(MachineMatrix.Direction.Right)).ShouldBeTrue();
        rig.Switcher.ReturnLocal(SwitchTrigger.SessionLoss).ShouldBeTrue();
        rig.Switcher.SwitchToIndex(2).ShouldBeTrue();
        rig.Switcher.ReturnLocal().ShouldBeTrue();
        rig.Switcher.ToggleAllPcMode().ShouldBeTrue();

        var changes = rig.Log.WithId(KvmLogEvents.OwnershipChanged.Id);
        changes.Select(c => (c.Prop<MachineId>("From"), c.Prop<MachineId>("To"), c.Prop<SwitchTrigger>("Cause")))
            .ShouldBe(
            [
                (SelfId, PeerRight, SwitchTrigger.Edge),
                (PeerRight, SelfId, SwitchTrigger.SessionLoss),
                (SelfId, PeerBelow, SwitchTrigger.Hotkey),
                (PeerBelow, SelfId, SwitchTrigger.Unspecified),
                (SelfId, MachineId.None, SwitchTrigger.Hotkey),
            ]);
        changes.ShouldAllBe(c => c.Level == LogLevel.Information);
    }

    [Fact]
    public void SessionDroppingRightAfterTheSwitch_IsRevertedAndLoggedAsAWarning()
    {
        var calls = 0;
        // Reachable for the pre-check, gone for the post-commit re-check.
        var rig = NewRig(isReachable: _ => ++calls == 1);

        rig.Switcher.SwitchToIndex(1).ShouldBeFalse();

        rig.Ownership.ActiveMachine.ShouldBe(SelfId);
        var revert = rig.Log.WithId(KvmLogEvents.SwitchDecision.Id)
            .Single(e => e.Level == LogLevel.Warning);
        revert.Prop<string>("Result").ShouldBe("RevertedSessionDropped");
        revert.Prop<MachineId>("Target").ShouldBe(PeerRight);
        rig.Log.WithId(KvmLogEvents.OwnershipChanged.Id)
            .Select(e => e.Prop<SwitchTrigger>("Cause"))
            .ShouldBe([SwitchTrigger.Hotkey, SwitchTrigger.Revert]);
    }

    [Fact]
    public void PushPastTheRemoteEdge_LogsTheActionAtDebug()
    {
        var rig = NewRig();
        rig.Switcher.OnEdgeHit(Hit(MachineMatrix.Direction.Right)).ShouldBeTrue();

        rig.Switcher.OnRemoteEdgeHit(MachineMatrix.Direction.Left, perpendicular: 30000).ShouldBeTrue();

        var push = rig.Log.WithId(KvmLogEvents.RemoteEdgePush.Id).ShouldHaveSingleItem();
        push.Level.ShouldBe(LogLevel.Debug);
        push.Prop<MachineId>("Active").ShouldBe(PeerRight);
        push.Prop<MachineMatrix.Direction>("Direction").ShouldBe(MachineMatrix.Direction.Left);
        push.Prop<MachineId>("Neighbour").ShouldBe(SelfId);
        push.Prop<string>("Action").ShouldBe("ReturnLocal");
        rig.Log.WithId(KvmLogEvents.OwnershipChanged.Id).Last()
            .Prop<SwitchTrigger>("Cause").ShouldBe(SwitchTrigger.RemoteEdge);
    }

    [Fact]
    public void SwitchToTheCurrentOwner_LogsOnlyAtTrace()
    {
        var quiet = NewRig(level: LogLevel.Debug);
        var loud = NewRig(level: LogLevel.Trace);

        quiet.Switcher.ReturnLocal().ShouldBeFalse();
        loud.Switcher.ReturnLocal().ShouldBeFalse();

        quiet.Log.Entries.ShouldBeEmpty();
        loud.Log.WithId(KvmLogEvents.SwitchNoChange.Id).ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Trace);
        loud.Switcher.CommittedSwitches.ShouldBe(0);
    }
}
