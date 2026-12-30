using System.Drawing;
using System.Windows.Threading;
using H.NotifyIcon;
using OtakKvm.App.ViewModels;

namespace OtakKvm.App.Tests;

/// <summary>
/// The tray icon of each state, and the .ico container it is built as: it
/// only loads when the directory header, the per-frame entries and the data
/// offsets agree with the PNG frames that follow.
/// </summary>
public sealed class TrayIconRendererTests
{
    [Fact]
    public void BuildIco_WritesHeaderEntriesAndFramesInOrder()
    {
        byte[] small = [1, 2, 3];
        byte[] large = [4, 5, 6, 7, 8];

        var ico = TrayIconRenderer.BuildIco([16, 256], [small, large]);

        Assert.Equal(0, BitConverter.ToUInt16(ico, 0)); // reserved
        Assert.Equal(1, BitConverter.ToUInt16(ico, 2)); // type: icon
        Assert.Equal(2, BitConverter.ToUInt16(ico, 4)); // frame count

        const int firstData = 6 + (16 * 2);
        AssertEntry(ico, 6, expectedSizeByte: 16, small.Length, firstData);
        AssertEntry(ico, 22, expectedSizeByte: 0, large.Length, firstData + small.Length);

        Assert.Equal(small, ico[firstData..(firstData + small.Length)]);
        Assert.Equal(large, ico[(firstData + small.Length)..]);
    }

    [Fact]
    public void BuildIco_RejectsMismatchedOrOutOfRangeFrames()
    {
        Assert.Throws<ArgumentException>(() => TrayIconRenderer.BuildIco([16, 32], [[1]]));
        Assert.Throws<ArgumentException>(() => TrayIconRenderer.BuildIco([], []));
        Assert.Throws<ArgumentOutOfRangeException>(() => TrayIconRenderer.BuildIco([257], [[1]]));
    }

    [Theory]
    [InlineData(nameof(TrayState.Disconnected), 16)]
    [InlineData(nameof(TrayState.Connecting), 20)]
    [InlineData(nameof(TrayState.Connected), 24)]
    [InlineData(nameof(TrayState.Error), 32)]
    public void CreateStateIcon_HasTheRequestedSizeAndTheBadgeOfTheState(string stateName, int size)
    {
        var state = Enum.Parse<TrayState>(stateName);

        using var icon = TrayIconRenderer.CreateStateIcon(state, new Size(size, size));

        icon.Size.ShouldBe(new Size(size, size));
        using var picture = icon.ToBitmap();
        var insideTheDot = (int)(size * 0.75f);
        picture.GetPixel(insideTheDot, insideTheDot).ToArgb()
            .ShouldBe(TrayIconRenderer.BadgeColor(state).ToArgb());
        picture.GetPixel(0, 0).A.ShouldBeLessThan((byte)255); // the logo's rounded corner stays see-through
    }

    /// <summary>
    /// The state icons used to be files in %TEMP% that the library read again
    /// on every change. Once they were gone, each change of the connection
    /// state raised an error dialog that blamed the Service.
    /// </summary>
    [Fact]
    public void ShowState_ReplacesTheIcon_WithoutReadingAFile()
    {
        var (shown, replacedWasDisposed, source, failures) = LogViewModelTests.OnStaThread(() =>
        {
            var failures = new List<Exception>();
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) =>
            {
                failures.Add(e.Exception);
                e.Handled = true;
            };
            using var tray = new TaskbarIcon();
            var shown = new List<int>();
            var replacedWasDisposed = new List<bool>();
            foreach (var state in new[] { TrayState.Connected, TrayState.Connecting, TrayState.Connected })
            {
                var replaced = tray.Icon;
                TrayHost.ShowState(tray, state);
                Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.Background);
                if (replaced is not null)
                {
                    replacedWasDisposed.Add(IsDisposed(replaced));
                }

                using var picture = tray.Icon!.ToBitmap();
                var insideTheDot = (int)(picture.Width * 0.75f);
                shown.Add(picture.GetPixel(insideTheDot, insideTheDot).ToArgb());
            }

            return (shown, replacedWasDisposed, tray.IconSource, failures);
        });

        failures.ShouldBeEmpty();
        shown.ShouldBe(new[] { TrayState.Connected, TrayState.Connecting, TrayState.Connected }
            .Select(state => TrayIconRenderer.BadgeColor(state).ToArgb()));
        replacedWasDisposed.ShouldBe([true, true]); // no icon handle left behind per change
        source.ShouldBeNull();
    }

    private static bool IsDisposed(Icon icon)
    {
        try
        {
            _ = icon.Handle;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    [Fact]
    public void BadgeColor_DiffersForEveryState()
    {
        var colors = Enum.GetValues<TrayState>().Select(TrayIconRenderer.BadgeColor).ToList();

        Assert.Equal(colors.Count, colors.Distinct().Count());
    }

    private static void AssertEntry(byte[] ico, int at, byte expectedSizeByte, int length, int offset)
    {
        Assert.Equal(expectedSizeByte, ico[at]);     // width
        Assert.Equal(expectedSizeByte, ico[at + 1]); // height
        Assert.Equal(1, BitConverter.ToUInt16(ico, at + 4));  // planes
        Assert.Equal(32, BitConverter.ToUInt16(ico, at + 6)); // bpp
        Assert.Equal(length, BitConverter.ToInt32(ico, at + 8));
        Assert.Equal(offset, BitConverter.ToInt32(ico, at + 12));
    }
}
