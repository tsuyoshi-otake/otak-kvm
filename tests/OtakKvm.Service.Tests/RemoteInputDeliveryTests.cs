using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.Injection;
using OtakKvm.Service;

namespace OtakKvm.Service.Tests;

public sealed class RemoteInputDeliveryTests
{
    private static readonly MachineId Self = new(0x11111111u);
    private static readonly MachineId Controller = new(0x22222222u);
    private static readonly MachineId Other = new(0x33333333u);

    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_DELETE = 0x2E;
    private const ushort VK_A = 0x41;
    private const ushort VK_LSHIFT = 0xA0;

    private readonly DiagnosticStubPeer _controller = new(Controller);
    private readonly DiagnosticStubPeer _other = new(Other);

    [Fact]
    public void FocusHandoff_BecomesAbsoluteMoveToEntryPoint()
    {
        var (delivery, injected, _) = Create(policy: null);
        var focus = new MachineFocusEvent
        {
            Origin = Controller, Target = Self, TimestampUnixNs = 42, EntryX = 500, EntryY = 32767,
        };

        delivery.Deliver(_controller, focus);

        var move = injected.ShouldHaveSingleItem().ShouldBeOfType<MouseMoveEvent>();
        (move.Absolute, move.VirtualX, move.VirtualY).ShouldBe((true, 500, 32767));
        (move.Origin, move.Target, move.TimestampUnixNs).ShouldBe((Controller, Self, 42L));
    }

    [Fact]
    public void InputEvents_ArePassedThroughUnchanged()
    {
        var (delivery, injected, _) = Create(policy: null);
        var key = Key(VK_A, KeyState.Down);
        var button = Button(MouseButton.Left, ButtonState.Down);

        delivery.Deliver(_controller, key);
        delivery.Deliver(_controller, button);

        injected.ShouldBe([key, button]);
    }

    [Fact]
    public void CtrlAltDel_WithThePolicy_BecomesSendSas_AndLeavesNoModifierDown()
    {
        var (delivery, injected, sas) = Create(policy: 1);

        foreach (var evt in SecureAttentionSequence.Build(Controller, Self))
        {
            delivery.Deliver(_controller, evt);
        }

        sas.Sent.ShouldBe(1);
        var keys = injected.Cast<KeyEvent>().Select(k => (k.VirtualKey, k.State)).ToList();
        keys.ShouldNotContain((VK_DELETE, KeyState.Down));
        keys.ShouldNotContain((VK_DELETE, KeyState.Up));
        // Ctrl and Alt are released before SendSAS, ahead of the peer's own releases.
        keys.ShouldBe(
        [
            (VK_LCONTROL, KeyState.Down),
            (VK_LMENU, KeyState.Down),
            (VK_LCONTROL, KeyState.Up),
            (VK_LMENU, KeyState.Up),
            (VK_LMENU, KeyState.Up),
            (VK_LCONTROL, KeyState.Up),
        ]);
    }

    [Fact]
    public void CtrlAltDel_WithoutThePolicy_IsInjectedAsKeys()
    {
        var (delivery, injected, sas) = Create(policy: null);
        var sequence = SecureAttentionSequence.Build(Controller, Self);

        foreach (var evt in sequence)
        {
            delivery.Deliver(_controller, evt);
        }

        sas.Sent.ShouldBe(0);
        injected.ShouldBe(sequence.Cast<InputEvent>());
    }

    [Fact]
    public void DeleteWithoutCtrlAndAlt_IsAnOrdinaryKey()
    {
        var (delivery, injected, sas) = Create(policy: 1);

        delivery.Deliver(_controller, Key(VK_LCONTROL, KeyState.Down));
        delivery.Deliver(_controller, Key(VK_DELETE, KeyState.Down));
        delivery.Deliver(_controller, Key(VK_DELETE, KeyState.Up));
        delivery.Deliver(_controller, Key(VK_LCONTROL, KeyState.Up));

        sas.Sent.ShouldBe(0);
        injected.Count.ShouldBe(4);
    }

    [Fact]
    public void ASecondCtrlAltDel_WhileStillHoldingCtrlAlt_IsSentAgain()
    {
        var (delivery, injected, sas) = Create(policy: 3);

        delivery.Deliver(_controller, Key(VK_LCONTROL, KeyState.Down));
        delivery.Deliver(_controller, Key(VK_LMENU, KeyState.Down));
        delivery.Deliver(_controller, Key(VK_DELETE, KeyState.Down));
        delivery.Deliver(_controller, Key(VK_DELETE, KeyState.Up));
        delivery.Deliver(_controller, Key(VK_DELETE, KeyState.Down));
        delivery.Deliver(_controller, Key(VK_DELETE, KeyState.Up));

        sas.Sent.ShouldBe(2);
        injected.Cast<KeyEvent>().ShouldNotContain(k => k.VirtualKey == VK_DELETE);
    }

    [Fact]
    public void ModifiersAreTrackedPerPeer_OnePeersCtrlDoesNotCompleteAnothersAltDel()
    {
        var (delivery, injected, sas) = Create(policy: 1);

        delivery.Deliver(_controller, Key(VK_LCONTROL, KeyState.Down));
        delivery.Deliver(_other, Key(VK_LMENU, KeyState.Down, Other));
        delivery.Deliver(_other, Key(VK_DELETE, KeyState.Down, Other));

        sas.Sent.ShouldBe(0);
        injected.Cast<KeyEvent>().Last().VirtualKey.ShouldBe(VK_DELETE);
    }

    [Fact]
    public void ReleaseHeldFrom_ReleasesWhatThatPeerStillHolds_NewestFirst_AndLogsIt()
    {
        var log = new DiagnosticLogCapture<RemoteInputDeliveryTests>();
        var (delivery, injected, _) = Create(policy: null, log);

        delivery.Deliver(_controller, Key(VK_LSHIFT, KeyState.Down));
        delivery.Deliver(_controller, Key(VK_A, KeyState.Down));
        delivery.Deliver(_controller, Key(VK_A, KeyState.Up));
        delivery.Deliver(_controller, Button(MouseButton.Left, ButtonState.Down));
        injected.Clear();

        delivery.ReleaseHeldFrom(_controller);

        injected.Select(Describe).ShouldBe(["Left Up", $"{VK_LSHIFT} Up"]);
        injected.ShouldAllBe(e => e.Target == Self);
        var entry = log.WithId(KvmLogEvents.HeldInputReleased.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Prop<int>("Released").ShouldBe(2);
        entry.Prop<MachineId>("Peer").ShouldBe(Controller);
        entry.Prop<string>("Reason").ShouldBe("PeerLost");

        // The state is gone with the session: a second detach does nothing.
        injected.Clear();
        delivery.ReleaseHeldFrom(_controller);
        injected.ShouldBeEmpty();
        log.WithId(KvmLogEvents.HeldInputReleased.Id).Count.ShouldBe(1);
    }

    [Fact]
    public void ReleaseHeldFrom_LeavesOtherPeersKeysDown()
    {
        var (delivery, injected, _) = Create(policy: null);

        delivery.Deliver(_controller, Key(VK_A, KeyState.Down));
        delivery.Deliver(_other, Key(VK_LSHIFT, KeyState.Down, Other));
        injected.Clear();

        delivery.ReleaseHeldFrom(_other);

        injected.Select(Describe).ShouldBe([$"{VK_LSHIFT} Up"]);
    }

    [Fact]
    public void ReleaseHeldFrom_AReplacedSession_LeavesTheNewSessionsKeysDown()
    {
        var (delivery, injected, _) = Create(policy: null);
        var reconnected = new DiagnosticStubPeer(Controller);

        delivery.Deliver(_controller, Key(VK_A, KeyState.Down));
        delivery.Deliver(reconnected, Key(VK_LSHIFT, KeyState.Down));
        injected.Clear();

        // The bridge detaches the old session after the new one attached.
        delivery.ReleaseHeldFrom(_controller);

        injected.Select(Describe).ShouldBe([$"{VK_A} Up"]);
    }

    [Fact]
    public void ReleaseHeldFrom_WithNothingHeld_InjectsAndLogsNothing()
    {
        var log = new DiagnosticLogCapture<RemoteInputDeliveryTests>();
        var (delivery, injected, _) = Create(policy: null, log);

        delivery.Deliver(_controller, Key(VK_A, KeyState.Down));
        delivery.Deliver(_controller, Key(VK_A, KeyState.Up));
        injected.Clear();

        delivery.ReleaseHeldFrom(_controller);
        delivery.ReleaseHeldFrom(_other);   // never delivered anything

        injected.ShouldBeEmpty();
        log.Entries.ShouldBeEmpty();
    }

    [Fact]
    public void ADetachRightAfterSendSas_DoesNotReleaseTheModifiersTwice()
    {
        var (delivery, injected, sas) = Create(policy: 1);

        delivery.Deliver(_controller, Key(VK_LCONTROL, KeyState.Down));
        delivery.Deliver(_controller, Key(VK_LMENU, KeyState.Down));
        delivery.Deliver(_controller, Key(VK_DELETE, KeyState.Down));
        sas.Sent.ShouldBe(1);
        injected.Clear();

        // The connection drops behind the secure desktop before the peer's releases arrive.
        delivery.ReleaseHeldFrom(_controller);

        injected.ShouldBeEmpty();
    }

    private static string Describe(InputEvent evt) => evt switch
    {
        KeyEvent k => $"{k.VirtualKey} {k.State}",
        MouseButtonEvent b => $"{b.Button} {b.State}",
        _ => evt.GetType().Name,
    };

    private static KeyEvent Key(ushort vk, KeyState state, MachineId? origin = null) => new()
    {
        Origin = origin ?? Controller, Target = Self, TimestampUnixNs = 7,
        VirtualKey = vk, ScanCode = 0, State = state,
    };

    private static MouseButtonEvent Button(MouseButton button, ButtonState state) => new()
    {
        Origin = Controller, Target = Self, TimestampUnixNs = 7, Button = button, State = state,
    };

    private static (RemoteInputDelivery Delivery, List<InputEvent> Injected, SasProbe Sas) Create(
        int? policy, ILogger? log = null)
    {
        var injected = new List<InputEvent>();
        var probe = new SasProbe();
        var sas = new SoftwareSas(readPolicy: () => policy, sendSas: () => probe.Sent++);
        var delivery = new RemoteInputDelivery(Self, evt =>
        {
            injected.Add(evt);
            return true;
        }, sas, logger: log);
        return (delivery, injected, probe);
    }

    private sealed class SasProbe
    {
        public int Sent { get; set; }
    }
}
