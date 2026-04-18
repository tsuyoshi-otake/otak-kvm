using System.Runtime.InteropServices;

namespace OtakKvm.Transport.Legacy.Protocol;

/// <summary>
/// Mouse payload, wire-compatible with MWB's <c>MOUSEDATA</c> struct
/// (<c>Core/MOUSEDATA.cs</c>). 16 bytes, sequential.
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public struct MouseData
{
    /// <summary>Virtualized X coordinate (0..65535) or relative delta; interpretation depends on dwFlags.</summary>
    public int X;

    /// <summary>Virtualized Y coordinate (0..65535) or relative delta.</summary>
    public int Y;

    /// <summary>Wheel delta (signed); used when dwFlags includes WM_MOUSEWHEEL / WM_MOUSEHWHEEL.</summary>
    public int WheelDelta;

    /// <summary>Win32 message code (WM_MOUSEMOVE / WM_LBUTTONDOWN / ...) mirroring hook lParam->Flags.</summary>
    public int DwFlags;
}
