using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.State;

namespace OtakKvm.Input.Tests;

/// <summary>
/// The captured-input gate against a small model of three machines: every
/// key or button each one currently sees as down. The invariant under test
/// is that after the user lets go of everything, no machine still holds a
/// key or button, whatever switches happened in between (#9), and that
/// input reaches only the machine that owns it (#25).
/// </summary>
public sealed class CapturedInputGateTests
{
    private static readonly MachineId Self = new(0x11111111u);
    private static readonly MachineId PeerB = new(0x22222222u);
    private static readonly MachineId PeerC = new(0x33333333u);

    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_LSHIFT = 0xA0;
    private const ushort VK_A = 0x41;

    [Fact]
    public void Local_KeysAndButtons_GoToTheOs_AndNothingIsForwarded()
    {
        using var h = new Harness();

        h.Physical(Key(VK_A, KeyState.Down)).ShouldBeFalse();
        h.Physical(Key(VK_A, KeyState.Up)).ShouldBeFalse();
        h.Physical(Wheel()).ShouldBeFalse();

        h.Forwarded.ShouldBeEmpty();
        h.NothingHeldAnywhere();
    }

    [Fact]
    public void RemoteOwner_GetsTheInput_AddressedToIt()
    {
        using var h = new Harness();
        h.Ownership.SwitchTo(PeerB);

        h.Physical(Key(VK_A, KeyState.Down)).ShouldBeTrue();
        h.Physical(Button(MouseButton.Left, ButtonState.Down)).ShouldBeTrue();
        h.Physical(Wheel()).ShouldBeTrue();

        h.Forwarded.ShouldAllBe(e => e.Target == PeerB);
        h.Forwarded.Count.ShouldBe(3);
        h.DownOn(PeerC).ShouldBeEmpty();
    }

    [Fact]
    public void AllPcMode_IsTheOnlyBroadcast()
    {
        using var h = new Harness();
        h.Ownership.SwitchTo(MachineId.None);

        h.Physical(Key(VK_A, KeyState.Down)).ShouldBeTrue();

        h.Forwarded.ShouldHaveSingleItem().Target.ShouldBe(MachineId.None);
    }

    [Fact]
    public void SwitchingAwayFromThisPc_WhileHoldingCtrlAlt_ReleasesThemHere()
    {
        // Scenario A: Ctrl+Alt held for a switch hotkey; the switch fires
        // while both are still down on this PC.
        var log = new DiagnosticLogCapture<CapturedInputGateTests>();
        using var h = new Harness(log);
        h.Physical(Key(VK_LCONTROL, KeyState.Down));
        h.Physical(Key(VK_LMENU, KeyState.Down));

        h.Ownership.SwitchTo(PeerB);

        h.InjectedLocal.Select(Describe).ShouldBe([$"{VK_LMENU} Up", $"{VK_LCONTROL} Up"]);
        h.DownOn(Self).ShouldBeEmpty();
        var entry = log.WithId(KvmLogEvents.HeldInputReleased.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Prop<int>("Released").ShouldBe(2);
        entry.Prop<MachineId>("Peer").ShouldBe(Self);
        entry.Prop<string>("Reason").ShouldBe("Switch");

        // Letting go afterwards leaves nothing down anywhere.
        h.Physical(Key(VK_LMENU, KeyState.Up));
        h.Physical(Key(VK_LCONTROL, KeyState.Up));
        h.NothingHeldAnywhere();
    }

    [Fact]
    public void SwitchingBackFromAPeer_ReleasesWhatThatPeerHolds()
    {
        // Scenario B: Shift held on peer B when the input comes home.
        using var h = new Harness();
        h.Ownership.SwitchTo(PeerB);
        h.Physical(Key(VK_LSHIFT, KeyState.Down));
        h.DownOn(PeerB).ShouldNotBeEmpty();

        h.Ownership.SwitchTo(Self);

        var release = h.Forwarded.Last().ShouldBeOfType<KeyEvent>();
        (release.VirtualKey, release.State, release.Target).ShouldBe((VK_LSHIFT, KeyState.Up, PeerB));
        h.DownOn(PeerB).ShouldBeEmpty();

        h.Physical(Key(VK_LSHIFT, KeyState.Up)).ShouldBeFalse();
        h.NothingHeldAnywhere();
    }

    [Fact]
    public void AnOwnerThatDropped_StillGetsItsReleasesAddressedToIt()
    {
        // Scenario C: B owns, B's session is lost, ownership returns home.
        // The releases go to B (the router drops them if B is gone; if B is
        // only briefly away they clear its keys) and never to C.
        using var h = new Harness();
        h.Ownership.SwitchTo(PeerB);
        h.Physical(Key(VK_LCONTROL, KeyState.Down));
        h.Physical(Button(MouseButton.Right, ButtonState.Down));

        h.Ownership.SwitchTo(Self);   // ReturnLocal on session loss

        h.Forwarded.Skip(2).Select(e => (Describe(e), e.Target)).ShouldBe(
        [
            ("Right Up", PeerB),
            ($"{VK_LCONTROL} Up", PeerB),
        ]);
        h.DownOn(PeerC).ShouldBeEmpty();
        h.InjectedLocal.ShouldBeEmpty();
    }

    [Fact]
    public void ADragAcrossAnEdge_EndsOnTheMachineWhereItStarted()
    {
        using var h = new Harness();
        h.Physical(Button(MouseButton.Left, ButtonState.Down)).ShouldBeFalse();

        h.Ownership.SwitchTo(PeerB);   // edge cross with the button down

        h.InjectedLocal.Select(Describe).ShouldBe(["Left Up"]);
        h.Physical(Button(MouseButton.Left, ButtonState.Up));
        h.NothingHeldAnywhere();
    }

    [Fact]
    public void PeerToPeer_ReleasesTheFirstPeersKeys_AndTheNewPeerGetsLaterPresses()
    {
        using var h = new Harness();
        h.Ownership.SwitchTo(PeerB);
        h.Physical(Key(VK_A, KeyState.Down));

        h.Ownership.SwitchTo(PeerC);
        h.Physical(Key(VK_LSHIFT, KeyState.Down));

        h.DownOn(PeerB).ShouldBeEmpty();
        h.DownOn(PeerC).ShouldHaveSingleItem().ShouldBe($"{VK_LSHIFT}");
        h.Physical(Key(VK_A, KeyState.Up));
        h.Physical(Key(VK_LSHIFT, KeyState.Up));
        h.NothingHeldAnywhere();
    }

    [Fact]
    public void AReleaseFollowsItsPress_WhenNoSwitchReleasedItFirst()
    {
        // A press recorded for B whose switch-time release has not run yet
        // (the hook raced the switch) still has its release sent to B.
        var tracker = new HeldInputTracker();
        tracker.Route(Key(VK_A, KeyState.Down), PeerB).ShouldBe(PeerB);
        tracker.Route(Key(VK_A, KeyState.Down), PeerC).ShouldBe(PeerB);   // auto-repeat keeps the destination
        tracker.Route(Key(VK_A, KeyState.Up), PeerC).ShouldBe(PeerB);
        tracker.Route(Key(VK_A, KeyState.Up), PeerC).ShouldBe(PeerC);     // nothing recorded any more
    }

    [Fact]
    public void Keys_AreMatchedByScanCode_SoANumLockChangeStillReleasesThem()
    {
        var tracker = new HeldInputTracker();
        tracker.Route(Key(0x24, KeyState.Down, scanCode: 0x47), PeerB);   // VK_HOME on numpad 7

        // NumLock flipped while the key was down: the release reports VK_NUMPAD7.
        tracker.Route(Key(0x67, KeyState.Up, scanCode: 0x47), Self).ShouldBe(PeerB);
        tracker.TakeReleases(PeerB, 1).ShouldBeEmpty();
    }

    [Fact]
    public void ASwitchWithNothingHeld_LogsNothing()
    {
        var log = new DiagnosticLogCapture<CapturedInputGateTests>();
        using var h = new Harness(log);

        h.Ownership.SwitchTo(PeerB);
        h.Ownership.SwitchTo(Self);

        log.Entries.ShouldBeEmpty();
        h.InjectedLocal.ShouldBeEmpty();
        h.Forwarded.ShouldBeEmpty();
    }

    [Fact]
    public void AfterDispose_ASwitchReleasesNothing()
    {
        var h = new Harness();
        h.Physical(Key(VK_A, KeyState.Down));

        h.Dispose();
        h.Ownership.SwitchTo(PeerB);

        h.InjectedLocal.ShouldBeEmpty();
    }

    [Fact]
    public void HoldsButton_IsTrueWhileAPressedMouseButtonIsDownOnThatMachine()
    {
        // #37: the switcher refuses edge pushes during a drag.
        var tracker = new HeldInputTracker();
        tracker.Route(Key(VK_A, KeyState.Down), Self);
        tracker.HoldsButton(Self).ShouldBeFalse();     // a key is not a drag

        tracker.Route(Button(MouseButton.Left, ButtonState.Down), PeerB);
        tracker.HoldsButton(PeerB).ShouldBeTrue();
        tracker.HoldsButton(Self).ShouldBeFalse();

        tracker.Route(Button(MouseButton.Left, ButtonState.Up), Self);   // the release goes where the press went
        tracker.HoldsButton(PeerB).ShouldBeFalse();
    }

    [Fact]
    public void HoldsButton_EndsWhenASwitchOrADesktopChangeReleasesTheButton()
    {
        using var h = new Harness();
        h.Physical(Button(MouseButton.Left, ButtonState.Down));
        h.Gate.HoldsButton(Self).ShouldBeTrue();

        h.Ownership.SwitchTo(PeerB);                 // a hotkey switch mid-drag
        h.Gate.HoldsButton(Self).ShouldBeFalse();

        h.Physical(Button(MouseButton.Right, ButtonState.Down));
        h.Gate.HoldsButton(PeerB).ShouldBeTrue();
        h.Gate.ReleaseAll("DesktopSwitch");           // its release would be lost on the secure desktop
        h.Gate.HoldsButton(PeerB).ShouldBeFalse();
    }

    [Fact]
    public void Engine_ReportsNoButtonHeld_UntilAButtonIsPressedThroughIt()
    {
        using var engine = new InputEngine();
        engine.IsMouseButtonHeldOn(Self).ShouldBeFalse();   // no ownership attached yet

        engine.AttachOwnership(new CursorOwnership(Self));

        engine.IsMouseButtonHeldOn(Self).ShouldBeFalse();
    }

    private static string Describe(InputEvent evt) => evt switch
    {
        KeyEvent k => $"{k.VirtualKey} {k.State}",
        MouseButtonEvent b => $"{b.Button} {b.State}",
        _ => evt.GetType().Name,
    };

    private static KeyEvent Key(ushort vk, KeyState state, ushort scanCode = 0) => new()
    {
        Origin = Self, Target = MachineId.None, TimestampUnixNs = 7,
        VirtualKey = vk, ScanCode = scanCode, State = state,
    };

    private static MouseButtonEvent Button(MouseButton button, ButtonState state) => new()
    {
        Origin = Self, Target = MachineId.None, TimestampUnixNs = 7, Button = button, State = state,
    };

    private static MouseWheelEvent Wheel() => new()
    {
        Origin = Self, Target = MachineId.None, TimestampUnixNs = 7, DeltaV = 120,
    };

    /// <summary>The gate wired to a model of what each machine sees as held.</summary>
    private sealed class Harness : IDisposable
    {
        private readonly Dictionary<MachineId, HashSet<string>> _down = new()
        {
            [Self] = [],
            [PeerB] = [],
            [PeerC] = [],
        };

        public Harness(ILogger? logger = null)
        {
            Gate = new CapturedInputGate(
                Ownership,
                evt =>
                {
                    InjectedLocal.Add(evt);
                    Apply(Self, evt);
                    return true;
                },
                evt =>
                {
                    Forwarded.Add(evt);
                    if (evt.Target == MachineId.None)
                    {
                        Apply(PeerB, evt);
                        Apply(PeerC, evt);
                    }
                    else
                    {
                        Apply(evt.Target, evt);
                    }
                },
                logger: logger);
        }

        public CursorOwnership Ownership { get; } = new(Self);

        public CapturedInputGate Gate { get; }

        public List<InputEvent> InjectedLocal { get; } = [];

        public List<InputEvent> Forwarded { get; } = [];

        /// <summary>A physical event from the hook; what the gate leaves to the OS lands on this PC.</summary>
        public bool Physical(InputEvent evt)
        {
            var absorbed = Gate.Route(evt);
            if (!absorbed)
            {
                Apply(Self, evt);
            }

            return absorbed;
        }

        public IReadOnlyCollection<string> DownOn(MachineId machine) => _down[machine];

        public void NothingHeldAnywhere()
        {
            foreach (var (machine, down) in _down)
            {
                down.ShouldBeEmpty($"still held on {machine}");
            }
        }

        public void Dispose() => Gate.Dispose();

        private void Apply(MachineId machine, InputEvent evt)
        {
            var down = _down[machine];
            switch (evt)
            {
                case KeyEvent k when k.State == KeyState.Down:
                    down.Add(k.ScanCode != 0 ? $"sc{k.ScanCode}" : $"{k.VirtualKey}");
                    break;
                case KeyEvent k:
                    down.Remove(k.ScanCode != 0 ? $"sc{k.ScanCode}" : $"{k.VirtualKey}");
                    break;
                case MouseButtonEvent b when b.State == ButtonState.Down:
                    down.Add($"{b.Button}");
                    break;
                case MouseButtonEvent b:
                    down.Remove($"{b.Button}");
                    break;
            }
        }
    }
}
