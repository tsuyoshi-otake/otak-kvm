using System.Runtime.InteropServices;
using System.Text;

namespace OtakKvm.Transport.Legacy.Protocol;

/// <summary>
/// Wire-compatible representation of MWB's <c>DATA</c> struct
/// (<c>Core/DATA.cs</c>). 64 bytes total; small packets use the first 32.
/// Uses an explicit union layout — multiple fields share the same offset.
/// </summary>
/// <remarks>
/// <para>
/// The exact field offsets are a hard compatibility contract with MWB and
/// must not change. See docs/PROTOCOL-LEGACY.md §5 for the canonical layout
/// reference.
/// </para>
/// <para>
/// Serialization is done through <see cref="AsBytes"/> / <see cref="FromBytes"/>
/// which memcpy the struct; no field-by-field serialization is needed because
/// the wire format is the struct's byte layout.
/// </para>
/// </remarks>
[StructLayout(LayoutKind.Explicit, Size = 64)]
public struct LegacyDATA
{
    public const int SmallSize = 32;
    public const int BigSize = 64;

    // ---------- mandatory header (bytes 0-15) ----------
    [FieldOffset(0)] public LegacyPackageType Type;   // 4 bytes (only low byte matters on wire)
    [FieldOffset(4)] public int Id;
    [FieldOffset(8)] public uint Src;
    [FieldOffset(12)] public uint Des;

    // ---------- offset 16: union (sized up to offset 31 for small packets) ----------
    [FieldOffset(16)] public long DateTime;
    [FieldOffset(16)] public MouseData Md;            // 16 bytes covers offsets 16-31
    [FieldOffset(16)] public uint Machine1;           // Handshake nonces
    [FieldOffset(20)] public uint Machine2;
    [FieldOffset(24)] public uint Machine3;
    [FieldOffset(28)] public uint Machine4;
    [FieldOffset(16)] public uint PostAction;         // ClipboardPostAction: Other/Desktop/Mspaint

    // ---------- offset 24: keyboard-specific; overlaps with Machine3/4 ----------
    [FieldOffset(24)] public KeybdData Kd;

    // ---------- big packet only: MachineName (offsets 32-63) ----------
    [FieldOffset(32)] public long MachineNameP1;
    [FieldOffset(40)] public long MachineNameP2;
    [FieldOffset(48)] public long MachineNameP3;
    [FieldOffset(56)] public long MachineNameP4;

    /// <summary>
    /// True when this packet type requires 64 bytes on the wire. See
    /// <see cref="LegacyPackageTypeExtensions.IsBigPackage"/>.
    /// </summary>
    public readonly bool IsBigPackage => Type.IsBigPackage();

    /// <summary>
    /// Number of bytes this packet occupies on the wire (32 or 64).
    /// </summary>
    public readonly int WireSize => IsBigPackage ? BigSize : SmallSize;

    /// <summary>
    /// Get the MachineName as a trimmed ASCII string. Only meaningful on big packets.
    /// </summary>
    public readonly string ReadMachineName()
    {
        Span<byte> bytes = stackalloc byte[32];
        MemoryMarshal.Write(bytes, in MachineNameP1);
        MemoryMarshal.Write(bytes[8..], in MachineNameP2);
        MemoryMarshal.Write(bytes[16..], in MachineNameP3);
        MemoryMarshal.Write(bytes[24..], in MachineNameP4);
        return Encoding.ASCII.GetString(bytes).TrimEnd(' ', '\0');
    }

    /// <summary>
    /// Set the MachineName; pads with spaces to 32 ASCII bytes. Only
    /// meaningful on big packets; ignored by receivers on small packets.
    /// </summary>
    public void WriteMachineName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        Span<byte> bytes = stackalloc byte[32];
        bytes.Fill((byte)' ');
        var byteCount = Encoding.ASCII.GetByteCount(name);
        if (byteCount > 32)
        {
            byteCount = 32;
        }

        Encoding.ASCII.GetBytes(name.AsSpan(0, Math.Min(name.Length, 32)), bytes);
        MachineNameP1 = MemoryMarshal.Read<long>(bytes);
        MachineNameP2 = MemoryMarshal.Read<long>(bytes[8..]);
        MachineNameP3 = MemoryMarshal.Read<long>(bytes[16..]);
        MachineNameP4 = MemoryMarshal.Read<long>(bytes[24..]);
    }

    /// <summary>
    /// Offset of the clipboard payload chunk inside a big packet. MWB
    /// streams clipboard data as a sequence of big packets whose bytes 16..63
    /// are a raw chunk of the UTF-16 clipboard content. See
    /// <c>Core/Clipboard.cs:253-306</c>.
    /// </summary>
    public const int ClipboardChunkOffset = 16;

    /// <summary>
    /// Size of the clipboard payload chunk in each big packet (48 bytes).
    /// </summary>
    public const int ClipboardChunkSize = 48;

    /// <summary>
    /// Expose the struct's native bytes as a span. The returned span aliases
    /// this instance's storage — do not escape it.
    /// </summary>
    public Span<byte> AsBytes() =>
        MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref this, 1));

    /// <summary>
    /// Write a clipboard payload chunk into this big-packet's body. The chunk
    /// occupies bytes 16..63 of the struct, overlapping the union fields.
    /// The caller must have set <see cref="Type"/> to one of the clipboard
    /// types. Shorter chunks are zero-padded.
    /// </summary>
    public void WriteClipboardChunk(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length > ClipboardChunkSize)
        {
            throw new ArgumentException(
                $"Clipboard chunk must be <= {ClipboardChunkSize} bytes.", nameof(chunk));
        }

        var body = AsBytes().Slice(ClipboardChunkOffset, ClipboardChunkSize);
        body.Clear();
        chunk.CopyTo(body);
    }

    /// <summary>
    /// Copy this big-packet's clipboard payload chunk (bytes 16..63) into the
    /// destination span, which must be at least <see cref="ClipboardChunkSize"/>
    /// bytes.
    /// </summary>
    public readonly void ReadClipboardChunk(Span<byte> destination)
    {
        if (destination.Length < ClipboardChunkSize)
        {
            throw new ArgumentException(
                $"Destination must be at least {ClipboardChunkSize} bytes.", nameof(destination));
        }

        var self = this;
        MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref self, 1))
            .Slice(ClipboardChunkOffset, ClipboardChunkSize)
            .CopyTo(destination);
    }

    /// <summary>
    /// Copy the struct's native bytes into the destination span. <paramref name="dest"/>
    /// must be at least <see cref="WireSize"/> bytes (32 for small, 64 for big).
    /// </summary>
    public void CopyTo(Span<byte> dest)
    {
        var size = WireSize;
        if (dest.Length < size)
        {
            throw new ArgumentException($"Destination span must be at least {size} bytes.", nameof(dest));
        }

        AsBytes()[..size].CopyTo(dest);
    }

    /// <summary>
    /// Parse a <see cref="LegacyDATA"/> from a 64-byte source (or 32-byte small
    /// packet followed by 32 bytes of zeros). Source is copied; no aliasing.
    /// </summary>
    public static LegacyDATA FromBytes(ReadOnlySpan<byte> source)
    {
        if (source.Length < SmallSize)
        {
            throw new ArgumentException($"Source must be at least {SmallSize} bytes.", nameof(source));
        }

        Span<byte> buffer = stackalloc byte[BigSize];
        source[..Math.Min(source.Length, BigSize)].CopyTo(buffer);
        return MemoryMarshal.Read<LegacyDATA>(buffer);
    }
}
