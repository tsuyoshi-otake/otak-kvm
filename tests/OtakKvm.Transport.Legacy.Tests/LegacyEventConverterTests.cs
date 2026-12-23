using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Bridge;
using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Transport.Legacy.Tests;

public class LegacyEventConverterTests
{
    private const long Ts = 1_700_000_000_000_000_000L;
    private static readonly MachineId Origin = new(0xAAAA1111);
    private static readonly MachineId Target = new(0xBBBB2222);

    [Fact]
    public void ToInputEvent_CopiesThePacketIdIntoSequence()
    {
        var source = new KeyEvent
        {
            Origin = Origin,
            Target = Target,
            TimestampUnixNs = Ts,
            VirtualKey = 0x41,
            ScanCode = 0x1E,
            State = KeyState.Down,
        };
        var first = LegacyEventConverter.FromInputEvent(source, "HOST", 41)!.Value;
        var second = LegacyEventConverter.FromInputEvent(source with { State = KeyState.Up }, "HOST", 42)!.Value;

        LegacyEventConverter.ToInputEvent(first, Ts)!.Sequence.ShouldBe(41);
        LegacyEventConverter.ToInputEvent(second, Ts)!.Sequence.ShouldBe(42);
    }

    [Fact]
    public void FromInputEvent_AddressesThePacketToTheTarget_AndBroadcastsOnlyWithoutOne()
    {
        // #25: MWB peers read Des, so a targeted event must carry the owner's id.
        var key = new KeyEvent
        {
            Origin = Origin,
            Target = Target,
            TimestampUnixNs = Ts,
            VirtualKey = 0x41,
            ScanCode = 0x1E,
            State = KeyState.Down,
        };

        LegacyEventConverter.FromInputEvent(key, "HOST", 1)!.Value.Des.ShouldBe(Target.Value);
        LegacyEventConverter.FromInputEvent(key with { Target = MachineId.None }, "HOST", 2)!.Value.Des
            .ShouldBe(255u);   // MWB ID.ALL
    }

    [Fact]
    public void MouseMove_RoundTrips()
    {
        var source = new MouseMoveEvent
        {
            Origin = Origin,
            Target = Target,
            TimestampUnixNs = Ts,
            DeltaX = 0,
            DeltaY = 0,
            Absolute = true,
            VirtualX = 30000,
            VirtualY = 15000,
        };

        var packet = LegacyEventConverter.FromInputEvent(source, "HOST", 1);
        packet.ShouldNotBeNull();
        packet!.Value.Type.ShouldBe(LegacyPackageType.Mouse);
        packet.Value.Md.X.ShouldBe(30000);
        packet.Value.Md.Y.ShouldBe(15000);

        var roundTrip = LegacyEventConverter.ToInputEvent(packet.Value, Ts);
        roundTrip.ShouldBeOfType<MouseMoveEvent>();
        var back = (MouseMoveEvent)roundTrip!;
        back.VirtualX.ShouldBe(30000);
        back.VirtualY.ShouldBe(15000);
        back.Absolute.ShouldBeTrue();
    }

    [Theory]
    [InlineData(MouseButton.Left, ButtonState.Down)]
    [InlineData(MouseButton.Left, ButtonState.Up)]
    [InlineData(MouseButton.Right, ButtonState.Down)]
    [InlineData(MouseButton.Right, ButtonState.Up)]
    [InlineData(MouseButton.Middle, ButtonState.Down)]
    [InlineData(MouseButton.Middle, ButtonState.Up)]
    public void MouseButton_RoundTrips(MouseButton button, ButtonState state)
    {
        var source = new MouseButtonEvent
        {
            Origin = Origin,
            Target = Target,
            TimestampUnixNs = Ts,
            Button = button,
            State = state,
        };

        var packet = LegacyEventConverter.FromInputEvent(source, "HOST", 1);
        packet.ShouldNotBeNull();
        packet!.Value.Type.ShouldBe(LegacyPackageType.Mouse);

        var roundTrip = LegacyEventConverter.ToInputEvent(packet.Value, Ts);
        var back = roundTrip.ShouldBeOfType<MouseButtonEvent>();
        back.Button.ShouldBe(button);
        back.State.ShouldBe(state);
    }

    // MWB carries the X button number in WheelDelta (InputHook.cs) and hands
    // it to SendInput as mouseData; with 0 no button is pressed at all.
    [Theory]
    [InlineData(MouseButton.XButton1, ButtonState.Down, 0x020B, 1)]
    [InlineData(MouseButton.XButton1, ButtonState.Up, 0x020C, 1)]
    [InlineData(MouseButton.XButton2, ButtonState.Down, 0x020B, 2)]
    [InlineData(MouseButton.XButton2, ButtonState.Up, 0x020C, 2)]
    public void XButton_CarriesItsNumberInWheelDelta(MouseButton button, ButtonState state, int message, int number)
    {
        var source = new MouseButtonEvent
        {
            Origin = Origin, Target = Target, TimestampUnixNs = Ts, Button = button, State = state,
        };

        var packet = LegacyEventConverter.FromInputEvent(source, "HOST", 1)!.Value;
        packet.Md.DwFlags.ShouldBe(message);
        packet.Md.WheelDelta.ShouldBe(number);

        var back = LegacyEventConverter.ToInputEvent(packet, Ts).ShouldBeOfType<MouseButtonEvent>();
        back.Button.ShouldBe(button);
        back.State.ShouldBe(state);
    }

    // otak-kvm up to 0.1.13 sent the X buttons without a number.
    [Fact]
    public void XButton_WithoutANumber_IsTheFirstOne()
    {
        var packet = new LegacyDATA
        {
            Type = LegacyPackageType.Mouse, Src = 1, Des = 2, Md = new MouseData { DwFlags = 0x020B },
        };

        LegacyEventConverter.ToInputEvent(packet, Ts)
            .ShouldBeOfType<MouseButtonEvent>().Button.ShouldBe(MouseButton.XButton1);
    }

    [Theory]
    [InlineData(MouseButton.Left)]
    [InlineData(MouseButton.Right)]
    [InlineData(MouseButton.Middle)]
    public void OtherButtons_LeaveWheelDeltaAtZero(MouseButton button)
    {
        var source = new MouseButtonEvent
        {
            Origin = Origin, Target = Target, TimestampUnixNs = Ts, Button = button, State = ButtonState.Down,
        };

        LegacyEventConverter.FromInputEvent(source, "HOST", 1)!.Value.Md.WheelDelta.ShouldBe(0);
    }

    // MWB "Move mouse relatively": each axis is moved 100000 away from 0
    // (Event.MOVE_MOUSE_RELATIVE), so it cannot be read as a position.
    [Theory]
    [InlineData(5, -3, 100005, -100003)]
    [InlineData(-1, 0, -100001, 100000)]
    [InlineData(0, 7, 100000, 100007)]
    public void RelativeMove_UsesMwbsOffset_AndRoundTrips(int dx, int dy, int wireX, int wireY)
    {
        var source = new MouseMoveEvent
        {
            Origin = Origin, Target = Target, TimestampUnixNs = Ts,
            DeltaX = dx, DeltaY = dy, Absolute = false, VirtualX = 0, VirtualY = 0,
        };

        var packet = LegacyEventConverter.FromInputEvent(source, "HOST", 1)!.Value;
        packet.Type.ShouldBe(LegacyPackageType.Mouse);
        packet.Md.X.ShouldBe(wireX);
        packet.Md.Y.ShouldBe(wireY);

        var back = LegacyEventConverter.ToInputEvent(packet, Ts).ShouldBeOfType<MouseMoveEvent>();
        back.Absolute.ShouldBeFalse();
        back.DeltaX.ShouldBe(dx);
        back.DeltaY.ShouldBe(dy);
    }

    // MWB reads a move as relative only when both axes carry the offset.
    [Theory]
    [InlineData(65535, 65535)]
    [InlineData(100000, 65535)]
    [InlineData(0, 0)]
    public void MoveWithoutTheOffsetOnBothAxes_IsAPosition(int x, int y)
    {
        var packet = new LegacyDATA
        {
            Type = LegacyPackageType.Mouse, Src = 1, Des = 2, Md = new MouseData { DwFlags = 0x0200, X = x, Y = y },
        };

        var move = LegacyEventConverter.ToInputEvent(packet, Ts).ShouldBeOfType<MouseMoveEvent>();
        move.Absolute.ShouldBeTrue();
        move.VirtualX.ShouldBe(x);
        move.VirtualY.ShouldBe(y);
    }

    // ScreenSaverGuard nudges with a move that goes nowhere. As a Mouse
    // packet it put the cursor of every MWB PC at the top-left corner, and
    // MWB takes any Mouse packet as "I am controlled now".
    [Fact]
    public void MoveThatGoesNowhere_IsAwake_NotAMousePacket()
    {
        var nudge = new MouseMoveEvent
        {
            Origin = Origin, Target = MachineId.None, TimestampUnixNs = Ts,
            DeltaX = 0, DeltaY = 0, Absolute = false, VirtualX = 0, VirtualY = 0,
        };

        var packet = LegacyEventConverter.FromInputEvent(nudge, "MY-HOST", 1)!.Value;
        packet.Type.ShouldBe(LegacyPackageType.Awake);
        packet.ReadMachineName().ShouldBe("MY-HOST");
    }

    [Fact]
    public void MouseWheel_VerticalRoundTrips()
    {
        var source = new MouseWheelEvent
        {
            Origin = Origin,
            Target = Target,
            TimestampUnixNs = Ts,
            DeltaV = 120,
        };

        var packet = LegacyEventConverter.FromInputEvent(source, "HOST", 1);
        packet.ShouldNotBeNull();
        packet!.Value.Md.WheelDelta.ShouldBe(120);

        var roundTrip = LegacyEventConverter.ToInputEvent(packet.Value, Ts);
        var back = roundTrip.ShouldBeOfType<MouseWheelEvent>();
        back.DeltaV.ShouldBe(120);
    }

    [Fact]
    public void MouseWheel_HorizontalRoundTrips()
    {
        var source = new MouseWheelEvent
        {
            Origin = Origin,
            Target = Target,
            TimestampUnixNs = Ts,
            DeltaH = -240,
        };

        var packet = LegacyEventConverter.FromInputEvent(source, "HOST", 1);
        packet.ShouldNotBeNull();
        packet!.Value.Md.WheelDelta.ShouldBe(-240);

        var roundTrip = LegacyEventConverter.ToInputEvent(packet.Value, Ts);
        var back = roundTrip.ShouldBeOfType<MouseWheelEvent>();
        back.DeltaH.ShouldBe(-240);
    }

    [Fact]
    public void Key_Down_RoundTrips()
    {
        var source = new KeyEvent
        {
            Origin = Origin,
            Target = Target,
            TimestampUnixNs = Ts,
            VirtualKey = 0x41,  // 'A'
            ScanCode = 0,
            State = KeyState.Down,
            Extended = false,
        };

        var packet = LegacyEventConverter.FromInputEvent(source, "HOST", 1);
        packet.ShouldNotBeNull();
        packet!.Value.Type.ShouldBe(LegacyPackageType.Keyboard);
        packet.Value.Kd.WVk.ShouldBe(0x41);
        packet.Value.Kd.DwFlags.ShouldBe(0);   // not up, not extended

        var back = LegacyEventConverter.ToInputEvent(packet.Value, Ts)
            .ShouldBeOfType<KeyEvent>();
        back.VirtualKey.ShouldBe((ushort)0x41);
        back.State.ShouldBe(KeyState.Down);
        back.Extended.ShouldBeFalse();
    }

    [Fact]
    public void Key_UpExtended_RoundTrips()
    {
        var source = new KeyEvent
        {
            Origin = Origin,
            Target = Target,
            TimestampUnixNs = Ts,
            VirtualKey = 0x25,  // VK_LEFT
            ScanCode = 0,
            State = KeyState.Up,
            Extended = true,
        };

        var packet = LegacyEventConverter.FromInputEvent(source, "HOST", 1);
        packet.ShouldNotBeNull();
        packet!.Value.Kd.DwFlags.ShouldBe(0x81); // LLKHF_EXTENDED | LLKHF_UP

        var back = LegacyEventConverter.ToInputEvent(packet.Value, Ts)
            .ShouldBeOfType<KeyEvent>();
        back.State.ShouldBe(KeyState.Up);
        back.Extended.ShouldBeTrue();
    }

    [Fact]
    public void Hello_EncodesMachineName()
    {
        var source = new PeerHelloEvent
        {
            Origin = Origin,
            Target = MachineId.None,
            TimestampUnixNs = Ts,
            DisplayName = "alpha-03",
            Version = "mwb-legacy",
        };

        var packet = LegacyEventConverter.FromInputEvent(source, "self-ignored", 1);
        packet.ShouldNotBeNull();
        packet!.Value.Type.ShouldBe(LegacyPackageType.Hello);
        packet.Value.ReadMachineName().ShouldBe("alpha-03");

        var back = LegacyEventConverter.ToInputEvent(packet.Value, Ts)
            .ShouldBeOfType<PeerHelloEvent>();
        back.DisplayName.ShouldBe("alpha-03");
    }

    [Fact]
    public void Heartbeat_WritesSelfMachineName()
    {
        var source = new PeerHeartbeatEvent
        {
            Origin = Origin,
            Target = MachineId.None,
            TimestampUnixNs = Ts,
        };

        var packet = LegacyEventConverter.FromInputEvent(source, "MY-HOST", 1);
        packet.ShouldNotBeNull();
        packet!.Value.Type.ShouldBe(LegacyPackageType.Heartbeat);
        packet.Value.ReadMachineName().ShouldBe("MY-HOST");
    }

    [Theory]
    [InlineData(LegacyPackageType.Heartbeat)]
    [InlineData(LegacyPackageType.HeartbeatEx)]
    [InlineData(LegacyPackageType.HeartbeatExL2)]
    [InlineData(LegacyPackageType.HeartbeatExL3)]
    public void Heartbeats_AllVariantsMapToSameEvent(LegacyPackageType type)
    {
        var packet = new LegacyDATA { Type = type, Src = 1, Des = 0 };
        LegacyEventConverter.ToInputEvent(packet, Ts)
            .ShouldBeOfType<PeerHeartbeatEvent>();
    }

    [Fact]
    public void ByeBye_MapsToGoodbye()
    {
        var packet = new LegacyDATA { Type = LegacyPackageType.ByeBye, Src = 1 };
        LegacyEventConverter.ToInputEvent(packet, Ts).ShouldBeOfType<PeerGoodbyeEvent>();
    }

    [Fact]
    public void UnsupportedTypes_ReturnNull()
    {
        // Matrix / NextMachine / HideMouse etc — we choose to drop.
        new[]
        {
            LegacyPackageType.Matrix,
            LegacyPackageType.NextMachine,
            LegacyPackageType.HideMouse,
            LegacyPackageType.Awake,
            LegacyPackageType.MachineSwitched,
            LegacyPackageType.ClipboardAsk,
        }
        .ToList()
        .ForEach(t => LegacyEventConverter
            .ToInputEvent(new LegacyDATA { Type = t }, Ts)
            .ShouldBeNull());
    }

    [Fact]
    public void Target_AllMachines_MapsToNone()
    {
        var packet = new LegacyDATA
        {
            Type = LegacyPackageType.Mouse,
            Src = 1,
            Des = 255,  // ID.ALL
            Md = new MouseData { DwFlags = 0x0200, X = 1, Y = 2 },
        };
        var evt = LegacyEventConverter.ToInputEvent(packet, Ts);
        evt!.Target.ShouldBe(MachineId.None);
    }

    [Fact]
    public void TimestampToMwbTicks_IsMillisecondsSinceYearOne()
    {
        // MWB stamps DateTime.Now.Ticks / 10,000; the sub-ms part is dropped.
        LegacyEventConverter.TimestampToMwbTicks(0).ShouldBe(62_135_596_800_000L);
        LegacyEventConverter.TimestampToMwbTicks(1_999_999L).ShouldBe(62_135_596_800_001L);
        LegacyEventConverter.TimestampToMwbTicks(1_700_000_000_000_000_000L)
            .ShouldBe(new DateTime(2023, 11, 14, 22, 13, 20, DateTimeKind.Utc).Ticks / 10_000);
    }
}
