using System.Runtime.InteropServices;

namespace OtakKvm.Transport.Legacy.Protocol;

/// <summary>
/// Mouse payload, wire-compatible with MWB's <c>MOUSEDATA</c> struct
/// (<c>Core/MOUSEDATA.cs</c>). 16 bytes, sequential.
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public struct MouseData
{
    /// <summary>Virtualized X coordinate (0..65535), or a relative delta moved 100000 away from 0 (then Y is too).</summary>
    public int X;

    /// <summary>Virtualized Y coordinate (0..65535), or a relative delta moved 100000 away from 0 (then X is too).</summary>
    public int Y;

    /// <summary>Wheel delta (signed) for WM_MOUSEWHEEL / WM_MOUSEHWHEEL; the button number (1 or 2) for WM_XBUTTONDOWN / WM_XBUTTONUP.</summary>
    public int WheelDelta;

    /// <summary>Win32 message code (WM_MOUSEMOVE / WM_LBUTTONDOWN / ...) mirroring hook lParam->Flags.</summary>
    public int DwFlags;
}
