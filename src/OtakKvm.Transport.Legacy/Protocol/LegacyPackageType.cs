namespace OtakKvm.Transport.Legacy.Protocol;

/// <summary>
/// Mirrors MWB's <c>PackageType</c> enum. Values must match exactly; this is
/// the wire contract. See docs/PROTOCOL-LEGACY.md §6 for the full table.
/// </summary>
/// <remarks>
/// MWB declares this without a backing type, so the underlying integer is
/// 32-bit. Only the low byte ends up on the wire (header checksum/magic
/// overwrite bytes 1-3), but the struct layout depends on the 4-byte size.
/// </remarks>
public enum LegacyPackageType
{
    Invalid = 0xFF,
    Error = 0xFE,

    Hi = 2,
    Hello = 3,
    ByeBye = 4,

    Heartbeat = 20,
    Awake = 21,
    HideMouse = 50,
    HeartbeatEx = 51,
    HeartbeatExL2 = 52,
    HeartbeatExL3 = 53,

    Clipboard = 69,
    ClipboardDragDrop = 70,
    ClipboardDragDropEnd = 71,
    ExplorerDragDrop = 72,
    ClipboardCapture = 73,
    CaptureScreenCommand = 74,
    ClipboardDragDropOperation = 75,
    ClipboardDataEnd = 76,
    MachineSwitched = 77,
    ClipboardAsk = 78,
    ClipboardPush = 79,

    NextMachine = 121,
    Keyboard = 122,
    Mouse = 123,
    ClipboardText = 124,
    ClipboardImage = 125,

    Handshake = 126,
    HandshakeAck = 127,

    Matrix = 128,

    // Flags OR'd into Matrix; share numeric space with Hi (2) and ByeBye (4).
    // These are only meaningful when combined with Matrix (128).
    MatrixSwapFlag = 2,
    MatrixTwoRowFlag = 4,
}

public static class LegacyPackageTypeExtensions
{
    /// <summary>
    /// True if MWB serializes this packet type as 64 bytes (PACKAGE_SIZE_EX),
    /// otherwise 32 bytes (PACKAGE_SIZE). Mirrors <c>DATA.IsBigPackage</c>
    /// from MWB <c>Core/DATA.cs:124-133</c>.
    /// Only <c>Heartbeat_ex</c> (51) is big; <c>Heartbeat_ex_l2</c> / <c>_l3</c>
    /// (52, 53) are 32 bytes. Treating them as 64 swallowed the head of the
    /// next packet (observed: the first chunk of a PowerToys clipboard
    /// transfer, so the text could not be inflated).
    /// </summary>
    public static bool IsBigPackage(this LegacyPackageType type) =>
        type switch
        {
            LegacyPackageType.Hello
                or LegacyPackageType.Awake
                or LegacyPackageType.Heartbeat
                or LegacyPackageType.HeartbeatEx
                or LegacyPackageType.Handshake
                or LegacyPackageType.HandshakeAck
                or LegacyPackageType.ClipboardPush
                or LegacyPackageType.Clipboard
                or LegacyPackageType.ClipboardAsk
                or LegacyPackageType.ClipboardImage
                or LegacyPackageType.ClipboardText
                or LegacyPackageType.ClipboardDataEnd => true,
            _ => ((int)type & (int)LegacyPackageType.Matrix) == (int)LegacyPackageType.Matrix,
        };
}
