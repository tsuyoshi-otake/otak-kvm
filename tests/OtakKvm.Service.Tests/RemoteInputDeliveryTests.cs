using OtakKvm.Core;
using OtakKvm.Input.Injection;
using OtakKvm.Service;

namespace OtakKvm.Service.Tests;

public sealed class RemoteInputDeliveryTests
{
    private static readonly MachineId Self = new(0x11111111u);
    private static readonly MachineId Controller = new(0x22222222u);

    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_DELETE = 0x2E;

    [Fact]
    public void FocusHandoff_BecomesAbsoluteMoveToEntryPoint()
    {
        var (delivery, injected, _) = Create(policy: null);
        var focus = new MachineFocusEvent
        {
            Origin = Controller, Target = Self, TimestampUnixNs = 42, EntryX = 500, EntryY = 32767,
        };

        delivery.Deliver(focus);

        var move = injected.ShouldHaveSingleItem().ShouldBeOfType<MouseMoveEvent>();
        (move.Absolute, move.VirtualX, move.VirtualY).ShouldBe((true, 500, 32767));
        (move.Origin, move.Target, move.TimestampUnixNs).ShouldBe((Controller, Self, 42L));
    }

    [Fact]
    public void InputEvents_ArePassedThroughUnchanged()
    {
        var (delivery, injected, _) = Create(policy: null);
        var key = Key(0x41, KeyState.Down);

        delivery.Deliver(key);

        injected.ShouldHaveSingleItem().ShouldBeSameAs(key);
    }

    [Fact]
    public void CtrlAltDel_WithThePolicy_BecomesSendSas_AndLeavesNoModifierDown()
    {
        var (delivery, injected, sas) = Create(policy: 1);

        foreach (var evt in SecureAttentionSequence.Build(Controller))
        {
            delivery.Deliver(evt);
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
        var sequence = SecureAttentionSequence.Build(Controller);

        foreach (var evt in sequence)
        {
            delivery.Deliver(evt);
        }

        sas.Sent.ShouldBe(0);
        injected.ShouldBe(sequence.Cast<InputEvent>());
    }

    [Fact]
    public void DeleteWithoutCtrlAndAlt_IsAnOrdinaryKey()
    {
        var (delivery, injected, sas) = Create(policy: 1);

        delivery.Deliver(Key(VK_LCONTROL, KeyState.Down));
        delivery.Deliver(Key(VK_DELETE, KeyState.Down));
        delivery.Deliver(Key(VK_DELETE, KeyState.Up));
        delivery.Deliver(Key(VK_LCONTROL, KeyState.Up));

        sas.Sent.ShouldBe(0);
        injected.Count.ShouldBe(4);
    }

    [Fact]
    public void ASecondCtrlAltDel_WhileStillHoldingCtrlAlt_IsSentAgain()
    {
        var (delivery, injected, sas) = Create(policy: 3);

        delivery.Deliver(Key(VK_LCONTROL, KeyState.Down));
        delivery.Deliver(Key(VK_LMENU, KeyState.Down));
        delivery.Deliver(Key(VK_DELETE, KeyState.Down));
        delivery.Deliver(Key(VK_DELETE, KeyState.Up));
        delivery.Deliver(Key(VK_DELETE, KeyState.Down));
        delivery.Deliver(Key(VK_DELETE, KeyState.Up));

        sas.Sent.ShouldBe(2);
        injected.Cast<KeyEvent>().ShouldNotContain(k => k.VirtualKey == VK_DELETE);
    }

    private static KeyEvent Key(ushort vk, KeyState state) => new()
    {
        Origin = Controller, Target = MachineId.None, TimestampUnixNs = 7,
        VirtualKey = vk, ScanCode = 0, State = state,
    };

    private static (RemoteInputDelivery Delivery, List<InputEvent> Injected, SasProbe Sas) Create(int? policy)
    {
        var injected = new List<InputEvent>();
        var probe = new SasProbe();
        var sas = new SoftwareSas(readPolicy: () => policy, sendSas: () => probe.Sent++);
        var delivery = new RemoteInputDelivery(Self, evt =>
        {
            injected.Add(evt);
            return true;
        }, sas);
        return (delivery, injected, probe);
    }

    private sealed class SasProbe
    {
        public int Sent { get; set; }
    }
}
