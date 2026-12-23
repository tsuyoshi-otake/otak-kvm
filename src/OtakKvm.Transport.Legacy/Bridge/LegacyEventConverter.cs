using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Transport.Legacy.Bridge;

/// <summary>
/// Converts between MWB-wire <see cref="LegacyDATA"/> packets and otak-kvm's
/// canonical <see cref="InputEvent"/> hierarchy. This is the sole boundary
/// where protocol-specific types are translated to / from the common
/// representation; all code above this layer works with <see cref="InputEvent"/>.
/// </summary>
/// <remarks>
/// Mapping rules are specified in docs/PROTOCOL-LEGACY.md §14.
/// </remarks>
public static class LegacyEventConverter
{
    // Win32 WM_* message constants (subset used by MWB hooks).
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;
    private const int WM_MOUSEHWHEEL = 0x020E;

    // Win32 LLKHF_* flags.
    private const int LLKHF_EXTENDED = 0x01;
    private const int LLKHF_UP = 0x80;

    // MWB's Event.MOVE_MOUSE_RELATIVE: a relative move carries each delta this
    // far away from 0, on both axes, so it cannot be read as a position.
    private const int RelativeMoveOffset = 100_000;

    // Number of the second X button, carried in WheelDelta (as in mouseData).
    private const int XButton2Number = 2;

    private const string LegacyPeerVersion = "mwb-legacy";

    /// <summary>
    /// Attempt to convert a received <see cref="LegacyDATA"/> into an
    /// <see cref="InputEvent"/>. Returns <see langword="null"/> for packet
    /// types that have no otak-kvm equivalent (e.g. Matrix, NextMachine,
    /// HideMouse) — callers should treat these as diagnostic-only.
    /// </summary>
    public static InputEvent? ToInputEvent(in LegacyDATA packet, long timestampUnixNs)
    {
        var origin = new MachineId(packet.Src);
        var target = packet.Des == (uint)LegacyIdReserved.All
            ? MachineId.None
            : new MachineId(packet.Des);

        var evt = ToUnnumberedEvent(packet, origin, target, timestampUnixNs);

        // MWB numbers every packet; the id tells apart two events from the
        // same millisecond in the router's loop guard.
        return evt is null ? null : evt with { Sequence = packet.Id };
    }

    private static InputEvent? ToUnnumberedEvent(
        in LegacyDATA packet, MachineId origin, MachineId target, long timestampUnixNs)
    {
        return packet.Type switch
        {
            LegacyPackageType.Mouse => ToMouseEvent(packet, origin, target, timestampUnixNs),
            LegacyPackageType.Keyboard => ToKeyEvent(packet, origin, target, timestampUnixNs),
            LegacyPackageType.Hello => new PeerHelloEvent
            {
                Origin = origin,
                Target = target,
                TimestampUnixNs = timestampUnixNs,
                DisplayName = packet.ReadMachineName(),
                Version = LegacyPeerVersion,
            },
            LegacyPackageType.Heartbeat
                or LegacyPackageType.HeartbeatEx
                or LegacyPackageType.HeartbeatExL2
                or LegacyPackageType.HeartbeatExL3 => new PeerHeartbeatEvent
                {
                    Origin = origin,
                    Target = target,
                    TimestampUnixNs = timestampUnixNs,
                },
            LegacyPackageType.ByeBye => new PeerGoodbyeEvent
            {
                Origin = origin,
                Target = target,
                TimestampUnixNs = timestampUnixNs,
                Reason = null,
            },
            _ => null,
        };
    }

    /// <summary>
    /// Convert an <see cref="InputEvent"/> into a <see cref="LegacyDATA"/>
    /// packet. Returns <see langword="null"/> for events that don't map onto
    /// MWB (e.g. MatrixUpdate is emitted by Native but meaningless to MWB).
    /// The returned packet has no MachineName set; callers supply that for
    /// big-packet events (Hello / Heartbeat) via the <paramref name="myMachineName"/>
    /// parameter.
    /// </summary>
    public static LegacyDATA? FromInputEvent(InputEvent evt, string myMachineName, int packetId)
    {
        ArgumentNullException.ThrowIfNull(evt);
        ArgumentNullException.ThrowIfNull(myMachineName);

        var data = new LegacyDATA
        {
            Id = packetId,
            Src = evt.Origin.Value,
            Des = evt.Target == MachineId.None ? (uint)LegacyIdReserved.All : evt.Target.Value,
            DateTime = TimestampToMwbTicks(evt.TimestampUnixNs),
        };

        switch (evt)
        {
            case MouseMoveEvent { Absolute: false, DeltaX: 0, DeltaY: 0 }:
                // A keep-awake nudge (ScreenSaverGuard). MWB's packet for it is
                // Awake; any Mouse packet tells MWB it is being controlled.
                data.Type = LegacyPackageType.Awake;
                data.WriteMachineName(myMachineName);
                return data;

            case MouseMoveEvent m:
                data.Type = LegacyPackageType.Mouse;
                data.Md = new MouseData
                {
                    X = m.Absolute ? m.VirtualX : EncodeRelative(m.DeltaX),
                    Y = m.Absolute ? m.VirtualY : EncodeRelative(m.DeltaY),
                    WheelDelta = 0,
                    DwFlags = WM_MOUSEMOVE,
                };
                return data;

            case MouseButtonEvent b:
                data.Type = LegacyPackageType.Mouse;
                data.Md = new MouseData
                {
                    X = 0,
                    Y = 0,
                    WheelDelta = ButtonToXButtonNumber(b.Button),
                    DwFlags = ButtonToWm(b.Button, b.State),
                };
                return data;

            case MouseWheelEvent w:
                data.Type = LegacyPackageType.Mouse;
                data.Md = new MouseData
                {
                    X = 0,
                    Y = 0,
                    WheelDelta = w.DeltaV != 0 ? w.DeltaV : w.DeltaH,
                    DwFlags = w.DeltaH != 0 ? WM_MOUSEHWHEEL : WM_MOUSEWHEEL,
                };
                return data;

            case KeyEvent k:
                data.Type = LegacyPackageType.Keyboard;
                data.Kd = new KeybdData
                {
                    WVk = k.VirtualKey,
                    DwFlags = (k.Extended ? LLKHF_EXTENDED : 0)
                            | (k.State == KeyState.Up ? LLKHF_UP : 0),
                };
                return data;

            case PeerHelloEvent h:
                data.Type = LegacyPackageType.Hello;
                data.WriteMachineName(h.DisplayName ?? myMachineName);
                return data;

            case PeerHeartbeatEvent:
                data.Type = LegacyPackageType.Heartbeat;
                data.WriteMachineName(myMachineName);
                return data;

            case PeerGoodbyeEvent:
                data.Type = LegacyPackageType.ByeBye;
                return data;

            default:
                return null;
        }
    }

    private static InputEvent? ToMouseEvent(LegacyDATA p, MachineId origin, MachineId target, long ts)
    {
        var flags = p.Md.DwFlags;
        return flags switch
        {
            WM_MOUSEMOVE when IsRelative(p.Md.X) && IsRelative(p.Md.Y) => new MouseMoveEvent
            {
                Origin = origin,
                Target = target,
                TimestampUnixNs = ts,
                DeltaX = DecodeRelative(p.Md.X),
                DeltaY = DecodeRelative(p.Md.Y),
                Absolute = false,
                VirtualX = 0,
                VirtualY = 0,
            },
            WM_MOUSEMOVE => new MouseMoveEvent
            {
                Origin = origin,
                Target = target,
                TimestampUnixNs = ts,
                DeltaX = 0,
                DeltaY = 0,
                Absolute = true,
                VirtualX = p.Md.X,
                VirtualY = p.Md.Y,
            },
            WM_MOUSEWHEEL => new MouseWheelEvent
            {
                Origin = origin,
                Target = target,
                TimestampUnixNs = ts,
                DeltaV = p.Md.WheelDelta,
            },
            WM_MOUSEHWHEEL => new MouseWheelEvent
            {
                Origin = origin,
                Target = target,
                TimestampUnixNs = ts,
                DeltaH = p.Md.WheelDelta,
            },
            _ => WmToButton(flags, p.Md.WheelDelta) is (MouseButton button, ButtonState state)
                ? new MouseButtonEvent
                {
                    Origin = origin,
                    Target = target,
                    TimestampUnixNs = ts,
                    Button = button,
                    State = state,
                }
                : null,
        };
    }

    private static InputEvent ToKeyEvent(LegacyDATA p, MachineId origin, MachineId target, long ts) => new KeyEvent
    {
        Origin = origin,
        Target = target,
        TimestampUnixNs = ts,
        VirtualKey = (ushort)p.Kd.WVk,
        ScanCode = 0,   // MWB sends none; the injector then goes by virtual key
        State = (p.Kd.DwFlags & LLKHF_UP) != 0 ? KeyState.Up : KeyState.Down,
        Extended = (p.Kd.DwFlags & LLKHF_EXTENDED) != 0,
    };

    private static bool IsRelative(int coordinate) =>
        coordinate is >= RelativeMoveOffset or <= -RelativeMoveOffset;

    private static int EncodeRelative(int delta) =>
        delta < 0 ? delta - RelativeMoveOffset : delta + RelativeMoveOffset;

    private static int DecodeRelative(int coordinate) =>
        coordinate < 0 ? coordinate + RelativeMoveOffset : coordinate - RelativeMoveOffset;

    private static int ButtonToXButtonNumber(MouseButton button) => button switch
    {
        MouseButton.XButton1 => 1,
        MouseButton.XButton2 => XButton2Number,
        _ => 0,
    };

    // otak-kvm up to 0.1.13 sent the X buttons without a number.
    private static MouseButton XButtonFromNumber(int number) =>
        number == XButton2Number ? MouseButton.XButton2 : MouseButton.XButton1;

    private static (MouseButton, ButtonState)? WmToButton(int wm, int xButtonNumber) => wm switch
    {
        WM_LBUTTONDOWN => (MouseButton.Left, ButtonState.Down),
        WM_LBUTTONUP => (MouseButton.Left, ButtonState.Up),
        WM_RBUTTONDOWN => (MouseButton.Right, ButtonState.Down),
        WM_RBUTTONUP => (MouseButton.Right, ButtonState.Up),
        WM_MBUTTONDOWN => (MouseButton.Middle, ButtonState.Down),
        WM_MBUTTONUP => (MouseButton.Middle, ButtonState.Up),
        WM_XBUTTONDOWN => (XButtonFromNumber(xButtonNumber), ButtonState.Down),
        WM_XBUTTONUP => (XButtonFromNumber(xButtonNumber), ButtonState.Up),
        _ => null,
    };

    private static int ButtonToWm(MouseButton button, ButtonState state) => (button, state) switch
    {
        (MouseButton.Left, ButtonState.Down) => WM_LBUTTONDOWN,
        (MouseButton.Left, ButtonState.Up) => WM_LBUTTONUP,
        (MouseButton.Right, ButtonState.Down) => WM_RBUTTONDOWN,
        (MouseButton.Right, ButtonState.Up) => WM_RBUTTONUP,
        (MouseButton.Middle, ButtonState.Down) => WM_MBUTTONDOWN,
        (MouseButton.Middle, ButtonState.Up) => WM_MBUTTONUP,
        (MouseButton.XButton1 or MouseButton.XButton2, ButtonState.Down) => WM_XBUTTONDOWN,
        (MouseButton.XButton1 or MouseButton.XButton2, ButtonState.Up) => WM_XBUTTONUP,
        _ => WM_MOUSEMOVE,
    };

    /// <summary>
    /// Convert Unix-epoch nanoseconds to MWB's <c>DateTime.Now.Ticks / 10_000</c>
    /// (milliseconds since <c>0001-01-01 00:00:00 UTC</c>). MWB uses this
    /// monotonic-ish value for packet timestamps. Precision is milliseconds;
    /// dropping the sub-ms part is acceptable because MWB uses it only for
    /// rate-limiting diagnostics.
    /// </summary>
    public static long TimestampToMwbTicks(long unixNs)
    {
        var unixMs = unixNs / 1_000_000L;
        // 0001-01-01 → 1970-01-01 in milliseconds
        const long UnixEpochInMwbMs = 62_135_596_800_000L;
        return UnixEpochInMwbMs + unixMs;
    }
}

internal enum LegacyIdReserved : uint
{
    None = 0,
    All = 255,
}
