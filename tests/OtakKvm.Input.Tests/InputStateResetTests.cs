using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.Hooks;
using OtakKvm.Input.Hotkeys;
using OtakKvm.Input.State;

namespace OtakKvm.Input.Tests;

/// <summary>
/// Key state after the input desktop or session changed (#38). The
/// low-level hooks see no input while the lock screen, a UAC prompt or the
/// Ctrl+Alt+Del screen has it, so key-ups made there are lost; the engine
/// clears its modifier state and releases what is still recorded as held.
/// </summary>
public sealed class InputStateResetTests
{
    private static readonly MachineId Self = new(0x11111111u);
    private static readonly MachineId PeerB = new(0x22222222u);
    private static readonly MachineId PeerC = new(0x33333333u);

    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_LSHIFT = 0xA0;
    private const ushort VK_F1 = 0x70;
    private const ushort VK_A = 0x41;
    private const int WM_KEYDOWN = 0x0100;

    [Fact]
    public void ALostCtrlAltRelease_TurnsALaterF1IntoASwitch_UntilTheStateIsReset()
    {
        // The failure mode: Ctrl+Alt went down here, their releases happened
        // on the lock screen, and a plain F1 afterwards fired a hotkey.
        var hotkeys = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        hotkeys.HotkeyFired += fired.Add;
        hotkeys.HandleKey(KeyDown(VK_LCONTROL));
        hotkeys.HandleKey(KeyDown(VK_LMENU));

        hotkeys.HandleKey(KeyDown(VK_F1)).ShouldBeTrue();
        fired.ShouldBe([HotkeyAction.SwitchToMachine1]);

        hotkeys.Modifiers.Reset();

        hotkeys.HandleKey(KeyDown(VK_F1)).ShouldBeFalse();
        fired.Count.ShouldBe(1);
    }

    [Fact]
    public void ResetInputState_ClearsStaleModifiers_AndLogsTheReason()
    {
        var log = new DiagnosticLogCapture<InputStateResetTests>();
        using var engine = new InputEngine(log);
        engine.Modifiers.Update(VK_LCONTROL, isKeyDown: true);
        engine.Modifiers.Update(VK_LMENU, isKeyDown: true);

        engine.ResetInputState("SessionUnlock");

        (engine.Modifiers.Ctrl, engine.Modifiers.Alt, engine.Modifiers.Shift).ShouldBe((false, false, false));
        var entry = log.WithId(KvmLogEvents.InputStateReset.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Prop<string>("Reason").ShouldBe("SessionUnlock");
        entry.Prop<bool>("ModifiersWereDown").ShouldBeTrue();
    }

    [Fact]
    public void ResetInputState_WithNothingDown_StillLogsTheReset()
    {
        var log = new DiagnosticLogCapture<InputStateResetTests>();
        using var engine = new InputEngine(log);

        engine.ResetInputState("DesktopSwitch");

        var entry = log.WithId(KvmLogEvents.InputStateReset.Id).ShouldHaveSingleItem();
        entry.Prop<string>("Reason").ShouldBe("DesktopSwitch");
        entry.Prop<bool>("ModifiersWereDown").ShouldBeFalse();
    }

    [Fact]
    public void ReleaseAll_SendsAPeersHeldKeysBackToIt_AndLogsThePeer()
    {
        // A peer owns the input with Shift and the left button down when a
        // UAC prompt takes the desktop here: their releases are never
        // captured, so the peer must be told now.
        var log = new DiagnosticLogCapture<InputStateResetTests>();
        var (gate, ownership, injected, forwarded) = CreateGate(log);
        using var lifetime = gate;
        ownership.SwitchTo(PeerB);
        gate.Route(Key(VK_LSHIFT, KeyState.Down)).ShouldBeTrue();
        gate.Route(Button(MouseButton.Left, ButtonState.Down)).ShouldBeTrue();

        gate.ReleaseAll("DesktopSwitch");

        forwarded.Skip(2).Select(e => (Describe(e), e.Target)).ShouldBe(
        [
            ("Left Up", PeerB),
            ($"{VK_LSHIFT} Up", PeerB),
        ]);
        injected.ShouldBeEmpty();
        var entry = log.WithId(KvmLogEvents.HeldInputReleased.Id).ShouldHaveSingleItem();
        entry.Prop<int>("Released").ShouldBe(2);
        entry.Prop<MachineId>("Peer").ShouldBe(PeerB);
        entry.Prop<string>("Reason").ShouldBe("DesktopSwitch");
    }

    [Fact]
    public void ReleaseAll_InjectsThisPcsHeldKeys_AndForgetsThem()
    {
        var log = new DiagnosticLogCapture<InputStateResetTests>();
        var (gate, _, injected, forwarded) = CreateGate(log);
        using var lifetime = gate;
        gate.Route(Key(VK_LCONTROL, KeyState.Down)).ShouldBeFalse();
        gate.Route(Key(VK_LMENU, KeyState.Down)).ShouldBeFalse();

        gate.ReleaseAll("SessionLock");
        gate.ReleaseAll("SessionUnlock");   // nothing left to release

        injected.Select(Describe).ShouldBe([$"{VK_LMENU} Up", $"{VK_LCONTROL} Up"]);
        forwarded.ShouldBeEmpty();
        var entry = log.WithId(KvmLogEvents.HeldInputReleased.Id).ShouldHaveSingleItem();
        entry.Prop<MachineId>("Peer").ShouldBe(Self);
        entry.Prop<string>("Reason").ShouldBe("SessionLock");
    }

    [Fact]
    public void TakeAllReleases_ReturnsEveryPress_NewestFirst_EachToTheMachineThatSawIt()
    {
        var tracker = new HeldInputTracker();
        tracker.Route(Key(VK_A, KeyState.Down), PeerB);
        tracker.Route(Key(VK_LCONTROL, KeyState.Down), PeerC);
        tracker.Route(Button(MouseButton.Right, ButtonState.Down), Self);

        var releases = tracker.TakeAllReleases(timestampUnixNs: 42);

        releases.Select(e => (Describe(e), e.Target, e.TimestampUnixNs)).ShouldBe(
        [
            ("Right Up", Self, 42L),
            ($"{VK_LCONTROL} Up", PeerC, 42L),
            ($"{VK_A} Up", PeerB, 42L),
        ]);
        tracker.TakeAllReleases(43).ShouldBeEmpty();
    }

    [Fact]
    public void DesktopSwitchWatcher_InstallsOnAPumpThread()
    {
        // Exercises the SetWinEventHook signature; the switch itself needs
        // a real lock screen or UAC prompt.
        var watcher = new DesktopSwitchWatcher();
        var installed = false;
        var pump = new HookMessageThread();
        try
        {
            pump.Start(_ => installed = watcher.Install(() => { }));
        }
        finally
        {
            watcher.Dispose();
            pump.Dispose();
        }

        installed.ShouldBeTrue();
    }

    private static (CapturedInputGate Gate, CursorOwnership Ownership, List<InputEvent> Injected, List<InputEvent> Forwarded)
        CreateGate(ILogger log)
    {
        var ownership = new CursorOwnership(Self);
        var injected = new List<InputEvent>();
        var forwarded = new List<InputEvent>();
        var gate = new CapturedInputGate(
            ownership,
            evt => { injected.Add(evt); return true; },
            forwarded.Add,
            logger: log);
        return (gate, ownership, injected, forwarded);
    }

    private static string Describe(InputEvent evt) => evt switch
    {
        KeyEvent k => $"{k.VirtualKey} {k.State}",
        MouseButtonEvent b => $"{b.Button} {b.State}",
        _ => evt.GetType().Name,
    };

    private static LowLevelKeyboardEvent KeyDown(ushort vk) =>
        new(WindowMessage: WM_KEYDOWN, VirtualKey: vk, ScanCode: 0, Flags: 0, TimestampMs: 0);

    private static KeyEvent Key(ushort vk, KeyState state) => new()
    {
        Origin = Self, Target = MachineId.None, TimestampUnixNs = 7, VirtualKey = vk, ScanCode = 0, State = state,
    };

    private static MouseButtonEvent Button(MouseButton button, ButtonState state) => new()
    {
        Origin = Self, Target = MachineId.None, TimestampUnixNs = 7, Button = button, State = state,
    };
}
