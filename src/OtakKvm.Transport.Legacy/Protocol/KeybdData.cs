using System.Runtime.InteropServices;

namespace OtakKvm.Transport.Legacy.Protocol;

/// <summary>
/// Keyboard payload, wire-compatible with MWB's <c>KEYBDDATA</c> struct
/// (<c>Core/KEYBDDATA.cs</c>). 8 bytes, sequential.
/// </summary>
/// <remarks>
/// In the containing <see cref="LegacyDATA"/> union, this sits at offset 24,
/// leaving bytes 16-23 unused for Keyboard packets. Preserve that on the
/// wire; do not try to move it.
/// </remarks>
[StructLayout(LayoutKind.Sequential, Size = 8)]
public struct KeybdData
{
    /// <summary>Virtual-key code (see Win32 VK_*).</summary>
    public int WVk;

    /// <summary>Flags; bit 0x80 (LLKHF_UP) = key-up, bit 0x01 (LLKHF_EXTENDED) = extended key.</summary>
    public int DwFlags;
}
