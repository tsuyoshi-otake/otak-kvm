namespace OtakKvm.Core;

/// <summary>
/// Canonical, transport-agnostic event used throughout otak-kvm. Both native
/// (QUIC) and legacy (MWB-compat) transports serialize to and from this type
/// so bridging is a matter of pumping events between peers.
/// </summary>
public abstract record InputEvent
{
    /// <summary>Machine that physically produced the input.</summary>
    public required MachineId Origin { get; init; }

    /// <summary>Intended recipient. <see cref="MachineId.None"/> for broadcast.</summary>
    public required MachineId Target { get; init; }

    /// <summary>Sender's monotonic timestamp (ns since Unix epoch).</summary>
    public required long TimestampUnixNs { get; init; }

    /// <summary>
    /// Number that tells apart events sharing <see cref="Origin"/> and
    /// <see cref="TimestampUnixNs"/> — the timestamp only has millisecond
    /// resolution. <see cref="PacketRouter"/> stamps locally originated
    /// events; the Legacy transport copies MWB's packet id. 0 = not numbered
    /// (peers built before the field existed).
    /// </summary>
    public long Sequence { get; init; }
}

public sealed record MouseMoveEvent : InputEvent
{
    public required int DeltaX { get; init; }
    public required int DeltaY { get; init; }
    public bool Absolute { get; init; }
    public int VirtualX { get; init; }
    public int VirtualY { get; init; }
}

public enum MouseButton
{
    Left,
    Right,
    Middle,
    XButton1,
    XButton2,
}

public enum ButtonState
{
    Down,
    Up,
}

public sealed record MouseButtonEvent : InputEvent
{
    public required MouseButton Button { get; init; }
    public required ButtonState State { get; init; }
}

public sealed record MouseWheelEvent : InputEvent
{
    public int DeltaV { get; init; }
    public int DeltaH { get; init; }
}

public enum KeyState
{
    Down,
    Up,
}

public sealed record KeyEvent : InputEvent
{
    public required ushort VirtualKey { get; init; }
    public required ushort ScanCode { get; init; }
    public required KeyState State { get; init; }
    public bool Extended { get; init; }
}

public sealed record ClipboardTextEvent : InputEvent
{
    public required string Text { get; init; }
}

public sealed record ClipboardImageEvent : InputEvent
{
    public required string MimeType { get; init; }
    public required ReadOnlyMemory<byte> Data { get; init; }
}

public sealed record ClipboardFilesEvent : InputEvent
{
    public required IReadOnlyList<string> Paths { get; init; }
}

public sealed record PeerHelloEvent : InputEvent
{
    public required string DisplayName { get; init; }
    public required string Version { get; init; }
}

public sealed record PeerHeartbeatEvent : InputEvent;

public sealed record PeerGoodbyeEvent : InputEvent
{
    public string? Reason { get; init; }
}

/// <summary>
/// Sent when the local cursor has just crossed a screen edge into the
/// neighbour's matrix cell — the receiving peer should warp its cursor to
/// (<see cref="EntryX"/>, <see cref="EntryY"/>) in normalized 0..65535
/// coordinates and take ownership of input. Native-only; Legacy MWB
/// peers switch implicitly via out-of-bounds <see cref="MouseMoveEvent"/>s.
/// </summary>
public sealed record MachineFocusEvent : InputEvent
{
    public required int EntryX { get; init; }
    public required int EntryY { get; init; }
}

public sealed record MatrixUpdateEvent : InputEvent
{
    public required IReadOnlyDictionary<(int X, int Y), MachineId> Slots { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
}

/// <summary>
/// Sent by a joining peer as the first envelope on a fresh native
/// connection when it is attempting to pair rather than reconnect to an
/// already-paired peer. Carries the 6-digit PIN the inviter generated
/// out-of-band. Transport-specific — never reaches the input HAL.
/// </summary>
public sealed record PairingRequestEvent : InputEvent
{
    public required string Pin { get; init; }
    public required string DisplayName { get; init; }
}

/// <summary>
/// Sent by the inviter after processing a <see cref="PairingRequestEvent"/>.
/// <see cref="Accepted"/> is <see langword="true"/> when the PIN matched an
/// active invitation and both sides have persisted each other's fingerprint
/// in their <c>peers.json</c> store.
/// </summary>
public sealed record PairingResponseEvent : InputEvent
{
    public required bool Accepted { get; init; }
    public required string DisplayName { get; init; }
    public string? Reason { get; init; }
}
