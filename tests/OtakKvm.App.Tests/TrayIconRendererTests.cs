using System.IO;
using OtakKvm.App.ViewModels;

namespace OtakKvm.App.Tests;

/// <summary>
/// The .ico container the tray icon is written as: the shell only loads it
/// when the directory header, the per-frame entries and the data offsets
/// agree with the PNG frames that follow.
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

    [Fact]
    public void DeleteStateIcons_RemovesTheDirectoryAndItsIcons()
    {
        var dir = Path.Combine(Path.GetTempPath(), "otak-kvm-tests", Guid.NewGuid().ToString("N"), "otak-kvm-tray");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, $"{TrayState.Connected}.ico"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dir, $"{TrayState.Error}.ico"), [4, 5, 6]);

        TrayIconRenderer.DeleteStateIcons(dir);

        Directory.Exists(dir).ShouldBeFalse();
    }

    [Fact]
    public void DeleteStateIcons_LeavesAMissingOrBusyDirectoryWithoutThrowing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "otak-kvm-tests", Guid.NewGuid().ToString("N"), "otak-kvm-tray");

        Should.NotThrow(() => TrayIconRenderer.DeleteStateIcons(dir));

        Directory.CreateDirectory(dir);
        var busy = Path.Combine(dir, $"{TrayState.Connecting}.ico");
        using (new FileStream(busy, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            Should.NotThrow(() => TrayIconRenderer.DeleteStateIcons(dir));
            File.Exists(busy).ShouldBeTrue();
        }

        TrayIconRenderer.DeleteStateIcons(dir);
        Directory.Exists(dir).ShouldBeFalse();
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
