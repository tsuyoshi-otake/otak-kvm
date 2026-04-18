using OtakKvm.Input.State;

namespace OtakKvm.Input.Injection;

/// <summary>
/// Converts between pixel coordinates on the local virtual desktop and the
/// 0–65535 normalized coordinate space used both by MWB's wire protocol and
/// by <c>SendInput(MOUSEEVENTF_ABSOLUTE|MOUSEEVENTF_VIRTUALDESK)</c>.
/// </summary>
/// <remarks>
/// <para>
/// Win32 treats the virtual-desktop as <c>[0..65535] × [0..65535]</c>. The
/// mapping is: <c>normalized_x = (pixel_x - VirtualLeft) * 65535 /
/// VirtualWidth</c>. Edges snap to the nearest grid point, which is
/// important so a pixel at <c>VirtualRight - 1</c> normalizes to 65534 and
/// at <c>VirtualRight</c> (off-screen by 1) normalizes to 65535.
/// </para>
/// <para>
/// MWB normalizes the local screen (primary monitor only) to the same
/// 0–65535 range; when we receive a virtual-coord from an MWB peer, we
/// treat it as already-normalized and only rescale to local pixels before
/// calling SendInput.
/// </para>
/// </remarks>
public static class CoordinateMapper
{
    public const int NormalizedMax = 65535;

    /// <summary>
    /// Map a pixel-space coordinate into the normalized 0–65535 range for
    /// the given <paramref name="screen"/>. Out-of-bounds inputs are clamped.
    /// </summary>
    public static (int NormX, int NormY) PixelToNormalized(
        int pixelX, int pixelY, ScreenConfiguration screen)
    {
        var nx = NormalizeAxis(pixelX, screen.VirtualLeft, screen.VirtualWidth);
        var ny = NormalizeAxis(pixelY, screen.VirtualTop, screen.VirtualHeight);
        return (nx, ny);
    }

    /// <summary>
    /// Map a normalized 0–65535 coordinate back into the local virtual
    /// desktop's pixel space. Out-of-bounds inputs are clamped.
    /// </summary>
    public static (int PixelX, int PixelY) NormalizedToPixel(
        int normX, int normY, ScreenConfiguration screen)
    {
        var px = DenormalizeAxis(normX, screen.VirtualLeft, screen.VirtualWidth);
        var py = DenormalizeAxis(normY, screen.VirtualTop, screen.VirtualHeight);
        return (px, py);
    }

    private static int NormalizeAxis(int pixel, int virtualOrigin, int virtualExtent)
    {
        if (virtualExtent <= 0)
        {
            return 0;
        }

        var offset = pixel - virtualOrigin;
        var clamped = Math.Clamp(offset, 0, virtualExtent);
        // Round-half-up: (x * 65535 + extent/2) / extent.
        var scaled = ((long)clamped * NormalizedMax + virtualExtent / 2) / virtualExtent;
        return (int)Math.Clamp(scaled, 0, NormalizedMax);
    }

    private static int DenormalizeAxis(int normalized, int virtualOrigin, int virtualExtent)
    {
        if (virtualExtent <= 0)
        {
            return virtualOrigin;
        }

        var clamped = Math.Clamp(normalized, 0, NormalizedMax);
        var scaled = ((long)clamped * virtualExtent + NormalizedMax / 2) / NormalizedMax;
        return virtualOrigin + (int)scaled;
    }
}
