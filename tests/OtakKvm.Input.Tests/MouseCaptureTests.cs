using System.Diagnostics;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.Hooks;
using OtakKvm.Input.Interop;
using OtakKvm.Input.State;

namespace OtakKvm.Input.Tests;

/// <summary>
/// The mouse hook is installed only while it has a use (#81): a peer is
/// connected, or another machine has the input. And a move costs nothing more
/// than the edge check while this PC has the input.
/// </summary>
public sealed class MouseCaptureTests
{
    private static readonly MachineId Self = new(0x11111111u);
    private static readonly MachineId Peer = new(0x22222222u);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TheMouseHook_FollowsThePeers()
    {
        var log = new DiagnosticLogCapture<InputEngine>();
        var peers = false;
        using var engine = Started(() => Volatile.Read(ref peers), new CursorOwnership(Self), log: log);
        engine.MouseCaptureOn.ShouldBeFalse();

        Volatile.Write(ref peers, true);
        await Until(() => engine.MouseCaptureOn);

        Volatile.Write(ref peers, false);
        await Until(() => !engine.MouseCaptureOn);

        await Until(() => log.WithId(KvmLogEvents.MouseCaptureChanged.Id).Count == 3);
        log.WithId(KvmLogEvents.MouseCaptureChanged.Id).Select(e => e.Prop<string>("State")).ShouldBe(["Off", "On", "Off"]);
        log.WithId(KvmLogEvents.InputHookSilent.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task WithoutPeers_MouseInputReachesNoCallback_UntilOneConnects()
    {
        var peers = false;
        using var engine = Started(() => Volatile.Read(ref peers), new CursorOwnership(Self), realHooks: true);

        // A reference hook tells "no interactive desktop" (skip) from a result.
        // It counts first: hooks are called newest first.
        var reference = new HookHealth();
        LowLevelMouseHook? hook = null;
        using var pump = new HookMessageThread();
        pump.Start(_ =>
        {
            hook = new LowLevelMouseHook(reference);
            hook.Install(_ => false);
        });
        try
        {
            await NudgeUntil(() => reference.Events > 0);
            var before = engine.HookHealth.Events;
            var seen = reference.Events;
            await NudgeUntil(() => reference.Events >= seen + 10);
            engine.HookHealth.Events.ShouldBeLessThan(before + 5, "the mouse hook is still installed");

            Volatile.Write(ref peers, true);
            await Until(() => engine.MouseCaptureOn);
            before = engine.HookHealth.Events;
            await NudgeUntil(() => engine.HookHealth.Events >= before + 5);
        }
        finally
        {
            await pump.InvokeAsync(() => hook?.Dispose()).WaitAsync(Limit, CancellationToken.None);
        }

        static async Task NudgeUntil(Func<bool> done)
        {
            var watch = Stopwatch.StartNew();
            while (!done())
            {
                if (!HookCallbackTests.SendNudge() || watch.Elapsed > Limit)
                {
                    Assert.Skip("Injected input reaches no low-level hook (no interactive desktop).");
                }

                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
        }
    }

    [Fact]
    public async Task ARemoteOwner_NeedsTheMouse_EvenWithNoPeer_AndDuringADrag()
    {
        // ALL PC mode absorbs the mouse with nobody connected.
        var ownership = new CursorOwnership(Self);
        using var engine = Started(() => false, ownership, buttonDown: () => true);
        engine.MouseCaptureOn.ShouldBeFalse();

        ownership.SwitchTo(MachineId.None);
        await Until(() => engine.MouseCaptureOn);

        ownership.SwitchTo(Self);
        await Until(() => !engine.MouseCaptureOn);
    }

    [Fact]
    public async Task APeerThatConnectsDuringADrag_GetsTheMouseHookAfterIt()
    {
        // The gate never saw the press, so an edge push would cut the drag (#37).
        var checks = 0;
        var down = true;
        using var engine = Started(() => true, new CursorOwnership(Self), startsWithPeer: false, buttonDown: () =>
        {
            Interlocked.Increment(ref checks);
            return Volatile.Read(ref down);
        });

        await Until(() => Volatile.Read(ref checks) >= 2);
        engine.MouseCaptureOn.ShouldBeFalse();

        Volatile.Write(ref down, false);
        await Until(() => engine.MouseCaptureOn);
    }

    [Fact]
    public async Task AButtonHeldWhenTheHookGoes_IsForgotten_AndNotReleased()
    {
        // Its release goes unseen: left recorded, it would refuse edge pushes later.
        var peers = true;
        using var engine = Started(() => Volatile.Read(ref peers), new CursorOwnership(Self));
        engine.OnMouseCapturedAbsorbing(Raw(NativeMethods.WM_LBUTTONDOWN, 5, 5)).ShouldBeFalse();
        engine.IsMouseButtonHeldOn(Self).ShouldBeTrue();

        Volatile.Write(ref peers, false);
        await Until(() => !engine.MouseCaptureOn);

        engine.IsMouseButtonHeldOn(Self).ShouldBeFalse();
        engine.Captured.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task WithoutPeerPresence_TheMouseHookStays()
    {
        using var engine = new InputEngine();
        engine.AttachOwnership(new CursorOwnership(Self));
        engine.Start(Self, Limit, installHooks: () => { });
        await Task.Delay(HookWatchdog.CheckInterval * 1.5, TestContext.Current.CancellationToken);

        engine.MouseCaptureOn.ShouldBeTrue();
    }

    [Fact]
    public void ALocalMove_IsLeftToWindows_AndAllocatesNothing()
    {
        using var engine = new InputEngine(monitors: Monitors);
        engine.AttachOwnership(new CursorOwnership(Self));
        var move = Raw(NativeMethods.WM_MOUSEMOVE, 50, 50);
        engine.OnMouseCapturedAbsorbing(move).ShouldBeFalse();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            engine.OnMouseCapturedAbsorbing(move);
        }

        (GC.GetAllocatedBytesForCurrentThread() - before).ShouldBeLessThan(1000);
        engine.Captured.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public void ARemoteMove_IsSwallowed_AndSentToTheOwner()
    {
        using var engine = new InputEngine(monitors: Monitors);
        var ownership = new CursorOwnership(Self);
        engine.AttachOwnership(ownership);
        engine.Start(Self, Limit, installHooks: () => { });
        ownership.SwitchTo(Peer);
        var (x, y) = engine.ParkAnchor;

        engine.OnMouseCapturedAbsorbing(Raw(NativeMethods.WM_MOUSEMOVE, x, y)).ShouldBeTrue();   // calibration
        engine.Captured.TryRead(out _).ShouldBeFalse();
        engine.OnMouseCapturedAbsorbing(Raw(NativeMethods.WM_MOUSEMOVE, x + 10, y)).ShouldBeTrue();

        engine.Captured.TryRead(out var evt).ShouldBeTrue();
        var move = evt.ShouldBeOfType<MouseMoveEvent>();
        move.Target.ShouldBe(Peer);
        move.Origin.ShouldBe(Self);
        move.VirtualX.ShouldBeGreaterThan(32768);
    }

    [Fact]
    public void AMoveWithoutOwnership_IsStillCaptured()
    {
        using var engine = new InputEngine(monitors: Monitors);

        engine.OnMouseCapturedAbsorbing(Raw(NativeMethods.WM_MOUSEMOVE, 50, 50)).ShouldBeFalse();

        engine.Captured.TryRead(out var evt).ShouldBeTrue();
        evt.ShouldBeOfType<MouseMoveEvent>().Target.ShouldBe(MachineId.None);
    }

    private static readonly IMonitorLayout Monitors = new FixedMonitorLayout(new MonitorRect(0, 0, 1920, 1080));

    private static LowLevelMouseEvent Raw(int message, int x, int y) => new(message, x, y, 0, 0, 0, 0);

    private static InputEngine Started(
        Func<bool> anyPeer,
        CursorOwnership ownership,
        bool startsWithPeer = true,
        Func<bool>? buttonDown = null,
        DiagnosticLogCapture<InputEngine>? log = null,
        bool realHooks = false)
    {
        var engine = new InputEngine(log) { AnyMouseButtonDown = buttonDown ?? (() => false) };
        engine.AttachOwnership(ownership);
        var started = startsWithPeer;
        engine.AttachPeerPresence(() => Volatile.Read(ref started) && anyPeer());
        engine.Start(Self, Limit, installHooks: realHooks ? null : () => { });
        Volatile.Write(ref started, true);
        return engine;
    }

    private static async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            watch.Elapsed.ShouldBeLessThan(Limit);
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
