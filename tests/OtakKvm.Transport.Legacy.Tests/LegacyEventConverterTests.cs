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
