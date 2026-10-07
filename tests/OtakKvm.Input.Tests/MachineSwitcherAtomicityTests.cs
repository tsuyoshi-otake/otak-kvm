using System.Collections.Immutable;
using OtakKvm.Core;
using OtakKvm.Input.State;
using OtakKvm.Input.Switching;

namespace OtakKvm.Input.Tests;

/// <summary>
/// Ownership changes and their side effects are one step (C_OWN_4, C_OWN_5;
/// TLA+ findings F3, F6, G2 in specs/tla/README.md §9): cursor visibility
/// always matches the owner, and a session-loss return acts only on the
/// owner it observed.
/// </summary>
public sealed class MachineSwitcherAtomicityTests
{
    private static readonly MachineId SelfId = new(0x11111111u);
    private static readonly MachineId PeerRight = new(0x22222222u);
    private static readonly MachineId PeerBelow = new(0x33333333u);
    private static readonly ScreenConfiguration Screen1080 = new(0, 0, 1920, 1080);

    // How long a racing thread is given to slip into a switch. With the
    // switch gate it cannot, so the wait always runs out; without it, it
    // finishes well inside the window.
    private static readonly TimeSpan RaceWindow = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    // Reading order: Self = 0, PeerRight = 1, PeerBelow = 2.
    private static MachineMatrix BuildMatrix() =>
        new(4, 4, ImmutableDictionary<(int, int), MachineId>.Empty
            .Add((0, 0), SelfId).Add((1, 0), PeerRight).Add((0, 1), PeerBelow));

    private static EdgeHitInfo RightEdgeHit() =>
        new(MachineMatrix.Direction.Right, PixelX: 1919, PixelY: 540, Screen: Screen1080);

    [Fact]
    public void CursorVisibility_FollowsOwnership()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var applied = new List<bool>();
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { },
            screenProvider: () => Screen1080, setCursorHidden: applied.Add)
        {
            HideCursorWhenRemote = true,
        };

        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeTrue();
        switcher.SwitchToIndex(2).ShouldBeTrue();      // remote -> remote: stays hidden
        switcher.ToggleAllPcMode().ShouldBeTrue();     // remote -> ALL PC: stays hidden
        switcher.ToggleAllPcMode().ShouldBeTrue();     // ALL PC -> local: shown
        switcher.ReturnLocal().ShouldBeFalse();        // already local: no call

        applied.ShouldBe([true, false]);
    }

    [Fact]
    public void HideCursorWhenRemoteOff_NeverTouchesTheCursor()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var applied = new List<bool>();
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { },
            screenProvider: () => Screen1080, setCursorHidden: applied.Add);

        switcher.OnEdgeHit(RightEdgeHit());
        switcher.ReturnLocal();

        applied.ShouldBeEmpty();
    }

    [Fact]
    public void SwitchRevertedByRecheck_LeavesCursorVisible()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var applied = new List<bool>();
        var checks = 0;
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { },
            isReachable: _ => ++checks == 1,
            screenProvider: () => Screen1080, setCursorHidden: applied.Add)
        {
            HideCursorWhenRemote = true,
        };

        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeFalse();

        ownership.ActiveMachine.ShouldBe(SelfId);
        applied.ShouldBe([true, false]);
    }

    [Fact]
    public void ReturnRacingTheHide_LeavesCursorVisibleWhileLocal()
    {
        // F6: a session-loss return lands between the ownership write and
        // the hide of a switch to a remote. Unserialized, the return found
        // nothing to show and the late hide stuck while local.
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var gate = new object();
        var hidden = false;
        Thread? racer = null;
        using var raced = new ManualResetEventSlim();
        MachineSwitcher switcher = null!;
        switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { },
            screenProvider: () => Screen1080,
            setCursorHidden: hide =>
            {
                if (hide && racer is null)
                {
                    racer = new Thread(() =>
                    {
                        switcher.ReturnLocal(SwitchTrigger.SessionLoss);
                        raced.Set();
                    }) { IsBackground = true };
                    racer.Start();
                    raced.Wait(RaceWindow);
                }

                lock (gate)
                {
                    hidden = hide;
                }
            })
        {
            HideCursorWhenRemote = true,
        };

        switcher.OnEdgeHit(RightEdgeHit());
        racer.ShouldNotBeNull().Join(Deadline).ShouldBeTrue();

        ownership.ActiveMachine.ShouldBe(SelfId);
        lock (gate)
        {
            hidden.ShouldBeFalse();
        }
    }

    [Fact]
    public void ReturnLocalIfUnreachable_OwnerWithoutLiveSession_ReturnsHome()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var alive = true;
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { },
            isReachable: _ => alive, screenProvider: () => Screen1080);
        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeTrue();

        alive = false;

        switcher.ReturnLocalIfUnreachable(PeerRight).ShouldBeTrue();
        ownership.ActiveMachine.ShouldBe(SelfId);
    }

    [Fact]
    public void ReturnLocalIfUnreachable_SameIdStillLive_KeepsOwner()
    {
        // F3: the old session's loss notice arrives after a new session with
        // the same id was registered; the owner is healthy.
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { },
            isReachable: _ => true, screenProvider: () => Screen1080);
        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeTrue();

        switcher.ReturnLocalIfUnreachable(PeerRight).ShouldBeFalse();

        ownership.ActiveMachine.ShouldBe(PeerRight);
    }

    [Fact]
    public void ReturnLocalIfUnreachable_OtherOwnerOrLocalIds_DoNothing()
    {
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { },
            isReachable: id => id == PeerRight, screenProvider: () => Screen1080);
        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeTrue();

        switcher.ReturnLocalIfUnreachable(PeerBelow).ShouldBeFalse();
        switcher.ReturnLocalIfUnreachable(SelfId).ShouldBeFalse();
        switcher.ReturnLocalIfUnreachable(MachineId.None).ShouldBeFalse();

        ownership.ActiveMachine.ShouldBe(PeerRight);
    }

    [Fact]
    public void SwitchRacingTheLossCheck_IsNotUndoneByIt()
    {
        // G2: while the loss handler is checking the dead owner, the user
        // switches to a healthy machine. The return must act on the owner
        // it checked, never pull control away from the new one.
        var ownership = new CursorOwnership(SelfId);
        var matrix = BuildMatrix();
        var rightAlive = true;
        var armed = false;
        Thread? racer = null;
        using var raced = new ManualResetEventSlim();
        MachineSwitcher switcher = null!;
        switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { },
            isReachable: id =>
            {
                if (id == PeerRight && armed)
                {
                    armed = false;
                    racer = new Thread(() =>
                    {
                        switcher.SwitchToIndex(2);
                        raced.Set();
                    }) { IsBackground = true };
                    racer.Start();
                    raced.Wait(RaceWindow);
                }

                return id != PeerRight || rightAlive;
            },
            screenProvider: () => Screen1080);
        switcher.OnEdgeHit(RightEdgeHit()).ShouldBeTrue();

        rightAlive = false;
        armed = true;
        var returned = switcher.ReturnLocalIfUnreachable(PeerRight);
        racer.ShouldNotBeNull().Join(Deadline).ShouldBeTrue();

        returned.ShouldBeTrue();
        ownership.ActiveMachine.ShouldBe(PeerBelow);
    }
}
