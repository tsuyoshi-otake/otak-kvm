using OtakKvm.Service;

namespace OtakKvm.Service.Tests;

/// <summary>
/// A file name from a peer never escapes the folder, never names a device
/// or a stream, and never replaces a file that is already there (#32).
/// </summary>
public sealed class ReceivedFileStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "otak-kvm-received-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("CONSOLE.txt", "CONSOLE.txt")]
    [InlineData(" leading space.txt", " leading space.txt")]
    [InlineData(@"..\x", "x")]
    [InlineData("../x", "x")]
    [InlineData(@"D:\work\Desktop\plan.docx", "plan.docx")]
    [InlineData(@"\\server\share\a.txt", "a.txt")]
    public void SafeName_KeepsOnlyTheLastPart(string sent, string expected) =>
        ReceivedFileStore.SafeName(sent).ShouldBe(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"folder\")]
    [InlineData("a:b")]
    [InlineData("report.txt:hidden")]
    [InlineData("C:x")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a\u0001b")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("name.")]
    [InlineData("name ")]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("CON.txt")]
    [InlineData("CON .txt")]
    [InlineData("NUL.tar.gz")]
    [InlineData("AUX")]
    [InlineData("PRN")]
    [InlineData("COM1")]
    [InlineData("com9.log")]
    [InlineData("LPT1")]
    [InlineData("COM\u00B9")]
    [InlineData("LPT\u00B3.txt")]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$")]
    public void SafeName_RefusesUnsafeNames(string? sent) =>
        ReceivedFileStore.SafeName(sent).ShouldBeNull();

    [Fact]
    public void SafeName_RefusesNamesOverTheLengthLimit()
    {
        ReceivedFileStore.SafeName(new string('a', ReceivedFileStore.MaxNameLength)).ShouldNotBeNull();
        ReceivedFileStore.SafeName(new string('a', ReceivedFileStore.MaxNameLength + 1)).ShouldBeNull();
    }

    [Fact]
    public async Task Save_WritesTheContent_IntoAFolderItCreates()
    {
        var path = await ReceivedFileStore.SaveAsync(_dir, "a.txt", "hello"u8.ToArray(), TestContext.Current.CancellationToken);

        path.ShouldBe(Path.Combine(_dir, "a.txt"));
        (await File.ReadAllTextAsync(path!, TestContext.Current.CancellationToken)).ShouldBe("hello");
        Directory.GetFiles(_dir).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Save_NeverOverwrites_AndNumbersTheNewFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await ReceivedFileStore.SaveAsync(_dir, "a.txt", "one"u8.ToArray(), ct);
        var second = await ReceivedFileStore.SaveAsync(_dir, "a.txt", "two"u8.ToArray(), ct);
        var third = await ReceivedFileStore.SaveAsync(_dir, @"..\a.txt", "three"u8.ToArray(), ct);

        second.ShouldBe(Path.Combine(_dir, "a (1).txt"));
        third.ShouldBe(Path.Combine(_dir, "a (2).txt"));
        (await File.ReadAllTextAsync(first!, ct)).ShouldBe("one");
        (await File.ReadAllTextAsync(second!, ct)).ShouldBe("two");
        (await File.ReadAllTextAsync(third!, ct)).ShouldBe("three");
        Directory.GetFiles(_dir).Length.ShouldBe(3);
    }

    [Fact]
    public async Task Save_StepsAroundAFolderWithTheSameName()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "notes"));

        var path = await ReceivedFileStore.SaveAsync(_dir, "notes", new byte[] { 1, 2, 3 }, TestContext.Current.CancellationToken);

        path.ShouldBe(Path.Combine(_dir, "notes (1)"));
    }

    [Fact]
    public async Task Save_OfAnUnsafeName_WritesNothing()
    {
        var path = await ReceivedFileStore.SaveAsync(_dir, "NUL.txt", new byte[] { 1, 2, 3 }, TestContext.Current.CancellationToken);

        path.ShouldBeNull();
        Directory.Exists(_dir).ShouldBeFalse();
    }

    [Fact]
    public async Task Save_LeavesNoTemporaryFile()
    {
        var ct = TestContext.Current.CancellationToken;
        await ReceivedFileStore.SaveAsync(_dir, "a.bin", new byte[100_000], ct);

        Directory.GetFiles(_dir).ShouldAllBe(f => !f.EndsWith(".partial", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Save_IntoAPathThatIsAFile_Throws_AndLeavesTheFileAlone()
    {
        Directory.CreateDirectory(_dir);
        var notAFolder = Path.Combine(_dir, "blocker");
        await File.WriteAllTextAsync(notAFolder, "keep", TestContext.Current.CancellationToken);

        await Should.ThrowAsync<IOException>(() =>
            ReceivedFileStore.SaveAsync(notAFolder, "a.txt", new byte[] { 1 }, TestContext.Current.CancellationToken));

        (await File.ReadAllTextAsync(notAFolder, TestContext.Current.CancellationToken)).ShouldBe("keep");
    }
}
