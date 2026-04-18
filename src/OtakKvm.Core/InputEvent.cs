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

public sealed record MatrixUpdateEvent : InputEvent
{
    public required IReadOnlyDictionary<(int X, int Y), MachineId> Slots { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
}
