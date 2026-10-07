using OtakKvm.Core;
using OtakKvm.Service;

namespace OtakKvm.Service.Tests;

public sealed class RemoteInputDeliveryTests
{
    private static readonly MachineId Self = new(0x11111111u);
    private static readonly MachineId Controller = new(0x22222222u);

    [Fact]
    public void FocusHandoff_BecomesAbsoluteMoveToEntryPoint()
    {
        var injected = new List<InputEvent>();
        var focus = new MachineFocusEvent
        {
            Origin = Controller, Target = Self, TimestampUnixNs = 42, EntryX = 500, EntryY = 32767,
        };

        RemoteInputDelivery.Deliver(focus, Self, injected.Add);

        var move = injected.ShouldHaveSingleItem().ShouldBeOfType<MouseMoveEvent>();
        (move.Absolute, move.VirtualX, move.VirtualY).ShouldBe((true, 500, 32767));
        (move.Origin, move.Target, move.TimestampUnixNs).ShouldBe((Controller, Self, 42L));
    }

    [Fact]
    public void InputEvents_ArePassedThroughUnchanged()
    {
        var injected = new List<InputEvent>();
        var key = new KeyEvent
        {
            Origin = Controller, Target = MachineId.None, TimestampUnixNs = 7,
            VirtualKey = 0x41, ScanCode = 0x1E, State = KeyState.Down,
        };

        RemoteInputDelivery.Deliver(key, Self, injected.Add);

        injected.ShouldHaveSingleItem().ShouldBeSameAs(key);
    }
}
