using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using OtakKvm.App.ViewModels;

namespace OtakKvm.App;

/// <summary>
/// Draws the tray icon for a <see cref="TrayState"/>: the app logo with a
/// small status dot in the bottom-right corner (the badge style Windows
/// uses for Teams / OneDrive), so the tray keeps showing which app it is.
/// </summary>
/// <remarks>
/// Each size the shell may ask for (100–300 % scaling) is drawn on its own
/// rather than scaled from one bitmap, and stored as a PNG frame with real
/// alpha. <c>Bitmap.GetHicon</c> + <c>Icon.Save</c> drops the alpha
/// channel and leaves jagged black edges.
/// </remarks>
internal static class TrayIconRenderer
{
    private static readonly int[] Sizes = [16, 20, 24, 32, 40, 48];

    /// <summary>Logo background, used as the cut-out ring around the dot.</summary>
    private static readonly Color RingColor = Color.FromArgb(31, 41, 61);

    /// <summary>The dot colour for each state.</summary>
    internal static Color BadgeColor(TrayState state) => state switch
    {
        TrayState.Connected => Color.FromArgb(52, 199, 89),   // green
        TrayState.Connecting => Color.FromArgb(255, 176, 32), // amber
        TrayState.Error => Color.FromArgb(240, 68, 56),       // red
        _ => Color.FromArgb(150, 150, 150),                   // grey
    };

    /// <summary>
    /// Write the icon for <paramref name="state"/> to
    /// <paramref name="directory"/> and return its path.
    /// </summary>
    public static string WriteStateIcon(TrayState state, string directory)
    {
        using var logo = LoadLogo();
        var frames = Sizes.Select(size => RenderPng(logo, size, BadgeColor(state))).ToArray();

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{state}.ico");
        File.WriteAllBytes(path, BuildIco(Sizes, frames));
        return path;
    }

    /// <summary>
    /// Delete <paramref name="directory"/> and the icons
    /// <see cref="WriteStateIcon"/> wrote there (#39). Best effort: a file
    /// still in use or a directory already gone is left as it is.
    /// </summary>
    public static void DeleteStateIcons(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Next start writes the icons again; nothing to report.
        }
    }

    /// <summary>
    /// Pack PNG frames into an .ico file (Windows Vista+ reads PNG frames).
    /// <paramref name="sizes"/>[i] is the square size of <paramref name="pngFrames"/>[i].
    /// </summary>
    internal static byte[] BuildIco(IReadOnlyList<int> sizes, IReadOnlyList<byte[]> pngFrames)
    {
        if (sizes.Count != pngFrames.Count || sizes.Count == 0)
        {
            throw new ArgumentException("One size per frame, at least one frame.");
        }

        const int headerSize = 6;
        const int entrySize = 16;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((ushort)0);           // reserved
        w.Write((ushort)1);           // type: icon
        w.Write((ushort)sizes.Count);

        var offset = headerSize + (entrySize * sizes.Count);
        for (var i = 0; i < sizes.Count; i++)
        {
            var size = sizes[i];
            if (size is < 1 or > 256)
            {
                throw new ArgumentOutOfRangeException(nameof(sizes), size, "Icon frames are 1–256 px.");
            }

            w.Write((byte)(size == 256 ? 0 : size)); // width (0 means 256)
            w.Write((byte)(size == 256 ? 0 : size)); // height
            w.Write((byte)0);                        // palette size
            w.Write((byte)0);                        // reserved
            w.Write((ushort)1);                      // colour planes
            w.Write((ushort)32);                     // bits per pixel
            w.Write(pngFrames[i].Length);
            w.Write(offset);
            offset += pngFrames[i].Length;
        }

        foreach (var frame in pngFrames)
        {
            w.Write(frame);
        }

        w.Flush();
        return ms.ToArray();
    }

    private static Bitmap LoadLogo()
    {
        var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute))
            ?? throw new InvalidOperationException("Assets/app.ico is missing.");
        using var stream = resource.Stream;
        using var icon = new Icon(stream, 256, 256);
        return icon.ToBitmap();
    }

    private static byte[] RenderPng(Bitmap logo, int size, Color badge)
    {
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawImage(logo, new Rectangle(0, 0, size, size));

            // Dot ≈ 45 % of the icon, with a ring in the logo colour so it
            // reads on both light and dark taskbars.
            var dot = size * 0.45f;
            var ring = Math.Max(1f, size / 16f);
            var x = size - dot;
            var y = size - dot;
            using var ringBrush = new SolidBrush(RingColor);
            g.FillEllipse(ringBrush, x - ring, y - ring, dot + ring, dot + ring);
            using var badgeBrush = new SolidBrush(badge);
            g.FillEllipse(badgeBrush, x, y, dot - ring, dot - ring);
        }

        using var png = new MemoryStream();
        bmp.Save(png, ImageFormat.Png);
        return png.ToArray();
    }
}
