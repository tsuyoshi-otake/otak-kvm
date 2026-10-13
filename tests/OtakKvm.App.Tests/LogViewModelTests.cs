using System.Collections.Specialized;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using OtakKvm.App.ViewModels;
using OtakKvm.App.Views;

namespace OtakKvm.App.Tests;

public class LogViewModelTests
{
    // ---- pure parts: tail slicing -------------------------------------------------

    private static MemoryStream Utf8(string text) => new(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void ReadTail_StartingMidLine_DropsThePartialFirstLine_AndKeepsTheCompleteOnes()
    {
        // "first line\n" = 11 bytes, "second line\n" = 12, "third line\n" = 11. The last 20
        // bytes start inside "second line".
        using var stream = Utf8("first line\nsecond line\nthird line\n");

        var chunk = LogViewModel.ReadTail(stream, maxBytes: 20);

        chunk.Lines.ShouldBe(["third line"]);
        chunk.OlderOmitted.ShouldBeTrue();
        chunk.NextPosition.ShouldBe(34);
    }

    [Fact]
    public void ReadTail_StartingExactlyOnALineStart_KeepsThatFirstLine()
    {
        // The last 23 bytes are exactly "second line\nthird line\n"; the byte before them is '\n'.
        using var stream = Utf8("first line\nsecond line\nthird line\n");

        var chunk = LogViewModel.ReadTail(stream, maxBytes: 23);

        chunk.Lines.ShouldBe(["second line", "third line"]);
        chunk.OlderOmitted.ShouldBeTrue();
    }

    [Fact]
    public void ReadTail_FileSmallerThanTheLimit_ReturnsEveryLine_AndOmitsNothing()
    {
        using var stream = Utf8("one\ntwo\n");

        var chunk = LogViewModel.ReadTail(stream, maxBytes: 4096);

        chunk.Lines.ShouldBe(["one", "two"]);
        chunk.OlderOmitted.ShouldBeFalse();
        chunk.NextPosition.ShouldBe(8);
    }

    [Fact]
    public void ReadTail_CutInsideAMultiByteCharacter_DoesNotCorruptTheLinesThatFollow()
    {
        // "日本語のログ" is 18 bytes (3 per character) + '\n' = 19; "second\n" = 7. A cut 12 bytes
        // from the end lands inside the Japanese line.
        using var stream = Utf8("日本語のログ\nsecond\n");

        var chunk = LogViewModel.ReadTail(stream, maxBytes: 12);

        chunk.Lines.ShouldBe(["second"]);
        chunk.Lines[0].ShouldNotContain("�");
    }

    [Fact]
    public void ReadTail_OneLineLongerThanTheLimit_ReturnsNoLines()
    {
        using var stream = Utf8(new string('x', 100) + "\n");

        var chunk = LogViewModel.ReadTail(stream, maxBytes: 30);

        chunk.Lines.ShouldBeEmpty();
        chunk.NextPosition.ShouldBe(101);
    }

    [Fact]
    public void ReadFrom_ReturnsOnlyTheAppendedCompleteLines_AndLeavesAnUnfinishedLineForTheNextRead()
    {
        var stream = new MemoryStream();
        void Append(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            stream.Seek(0, SeekOrigin.End);
            stream.Write(bytes, 0, bytes.Length);
        }

        Append("one\ntwo\n");
        var first = LogViewModel.ReadTail(stream, maxBytes: 4096);
        first.Lines.ShouldBe(["one", "two"]);

        Append("three\nfou");
        var second = LogViewModel.ReadFrom(stream, first.NextPosition, stream.Length);
        second.Lines.ShouldBe(["three"]);
        second.NextPosition.ShouldBe(14); // just past "three\n"; "fou" is not consumed

        Append("r\n");
        var third = LogViewModel.ReadFrom(stream, second.NextPosition, stream.Length);
        third.Lines.ShouldBe(["four"]);
    }

    [Fact]
    public void ReadFrom_NothingAppended_ReturnsNoLines_AndKeepsThePosition()
    {
        using var stream = Utf8("one\n");

        var chunk = LogViewModel.ReadFrom(stream, position: 4, length: 4);

        chunk.Lines.ShouldBeEmpty();
        chunk.NextPosition.ShouldBe(4);
    }

    // ---- pure parts: line splitting ----------------------------------------------

    [Theory]
    [InlineData("a\r\nb\r\nc\r\n")]
    [InlineData("a\nb\nc\n")]
    [InlineData("a\r\nb\nc\r\n")]
    [InlineData("a\nb\nc")]
    [InlineData("\r\n\r\na\r\n\r\nb\n\nc\r\n")]
    public void SplitLines_CrLfAndLf_GiveTheSameLinesWithoutEmptyOnes(string text)
    {
        LogViewModel.SplitLines(text).ShouldBe(["a", "b", "c"]);
    }

    [Fact]
    public void SplitLines_VeryLongLine_IsCutAndMarked()
    {
        var lines = LogViewModel.SplitLines(new string('x', LogViewModel.MaxLineLength + 500) + "\nnext\n");

        lines.Count.ShouldBe(2);
        lines[0].Length.ShouldBeLessThan(LogViewModel.MaxLineLength + 50);
        lines[0].ShouldEndWith("省略）");
        lines[1].ShouldBe("next");
    }

    // ---- pure parts: level detection ---------------------------------------------

    [Theory]
    [InlineData("2026-10-08 12:34:56.789 +09:00 [VRB] trace", LogEntryLevel.Verbose)]
    [InlineData("2026-10-08 12:34:56.789 +09:00 [DBG] debug", LogEntryLevel.Debug)]
    [InlineData("2026-10-08 12:34:56.789 +09:00 [INF] info", LogEntryLevel.Information)]
    [InlineData("2026-10-08 12:34:56.789 +09:00 [WRN] warn", LogEntryLevel.Warning)]
    [InlineData("2026-10-08 12:34:56.789 +09:00 [ERR] error", LogEntryLevel.Error)]
    [InlineData("2026-10-08 12:34:56.789 +09:00 [FTL] fatal", LogEntryLevel.Fatal)]
    [InlineData("[ERR] without a timestamp", LogEntryLevel.Error)]
    public void DetectLevel_FindsEachSerilogLevelToken(string line, LogEntryLevel expected)
    {
        LogViewModel.DetectLevel(line).ShouldBe(expected);
    }

    [Theory]
    [InlineData("   at OtakKvm.Service.Foo.Bar() in Foo.cs:line 12")]
    [InlineData("System.IO.IOException: the pipe is broken")]
    [InlineData("")]
    public void DetectLevel_LineWithoutAToken_IsNull(string line)
    {
        LogViewModel.DetectLevel(line).ShouldBeNull();
    }

    [Fact]
    public void DetectLevel_TokenQuotedFarInsideTheMessage_IsNotTakenForTheLevel()
    {
        var line = "2026-10-08 12:34:56.789 +09:00 [INF] " + new string('x', 30) + " [ERR] quoted";

        LogViewModel.DetectLevel(line).ShouldBe(LogEntryLevel.Information);
    }

    [Fact]
    public void DetectLevel_TwoTokensNearTheStart_TheEarlierOneWins()
    {
        LogViewModel.DetectLevel("2026-10-08 12:34:56.789 +09:00 [INF] saw [ERR]").ShouldBe(LogEntryLevel.Information);
    }

    [Fact]
    public void Classify_ContinuationLines_TakeTheLevelOfTheEntryAbove()
    {
        var carry = LogEntryLevel.Information;
        var lines = LogViewModel.Classify(
            [
                "2026-10-08 12:00:00.000 +09:00 [INF] started",
                "2026-10-08 12:00:01.000 +09:00 [ERR] failed",
                "System.InvalidOperationException: boom",
                "   at A.B()",
                "2026-10-08 12:00:02.000 +09:00 [WRN] slow",
            ],
            ref carry);

        lines.Select(l => l.Level).ShouldBe(
        [
            LogEntryLevel.Information,
            LogEntryLevel.Error,
            LogEntryLevel.Error,
            LogEntryLevel.Error,
            LogEntryLevel.Warning,
        ]);
        carry.ShouldBe(LogEntryLevel.Warning);
    }

    // ---- view model against real files -------------------------------------------

    [Fact]
    public async Task Refresh_FirstRead_ShowsTheTail_WithLevels_AndNamesTheFile()
    {
        using var dir = new TempLogDir();
        var path = dir.Write(
            "service-20261008.log",
            Entry("INF", "started"),
            Entry("ERR", "failed"),
            "System.InvalidOperationException: boom");
        var vm = new LogViewModel(dir.Path);

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.HasProblem.ShouldBeFalse();
        vm.CurrentFile.ShouldBe(path);
        vm.Lines.Select(l => l.Level).ShouldBe(
            [LogEntryLevel.Information, LogEntryLevel.Error, LogEntryLevel.Error]);
        vm.Status.ShouldBe("3 行を表示中");
    }

    [Fact]
    public async Task Refresh_AfterAppend_AddsOnlyTheNewLines_WithoutRereadingTheFile()
    {
        using var dir = new TempLogDir();
        var path = dir.Write("service-20261008.log", Entry("INF", "one"), Entry("INF", "two"), Entry("INF", "three"));
        var vm = new LogViewModel(dir.Path);
        await vm.RefreshCommand.ExecuteAsync(null);
        var firstLine = vm.Lines[0];
        var changes = new List<NotifyCollectionChangedAction>();
        vm.Lines.CollectionChanged += (_, e) => changes.Add(e.Action);

        dir.Append(path, Entry("WRN", "four"), Entry("INF", "five"));
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.Lines.Count.ShouldBe(5);
        vm.Lines[3].Text.ShouldEndWith("[WRN] four");
        vm.Lines[4].Text.ShouldEndWith("[INF] five");
        vm.Lines[0].ShouldBeSameAs(firstLine);
        // Two plain additions and no Reset: the file was not read again from the top.
        changes.ShouldBe([NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Add]);
    }

    [Fact]
    public async Task Refresh_NothingNew_ChangesNothing()
    {
        using var dir = new TempLogDir();
        dir.Write("service-20261008.log", Entry("INF", "one"));
        var vm = new LogViewModel(dir.Path);
        await vm.RefreshCommand.ExecuteAsync(null);
        var changes = 0;
        vm.Lines.CollectionChanged += (_, _) => changes++;

        await vm.RefreshCommand.ExecuteAsync(null);

        changes.ShouldBe(0);
        vm.Lines.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Refresh_LineStillBeingWritten_AppearsOnlyOnceItIsComplete()
    {
        using var dir = new TempLogDir();
        var path = dir.Write("service-20261008.log", Entry("INF", "one"));
        var vm = new LogViewModel(dir.Path);
        await vm.RefreshCommand.ExecuteAsync(null);

        File.AppendAllText(path, "2026-10-08 12:00:09.000 +09:00 [INF] par");
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.Lines.Count.ShouldBe(1);

        File.AppendAllText(path, "tial\n");
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.Lines.Count.ShouldBe(2);
        vm.Lines[1].Text.ShouldEndWith("[INF] partial");
    }

    [Fact]
    public async Task Refresh_FileShrank_ReReadsTheTailInsteadOfKeepingOrMixingOldLines()
    {
        using var dir = new TempLogDir();
        var path = dir.Write("service-20261008.log", Entry("INF", "one"), Entry("INF", "two"), Entry("INF", "three"));
        var vm = new LogViewModel(dir.Path);
        await vm.RefreshCommand.ExecuteAsync(null);
        var changes = new List<NotifyCollectionChangedAction>();
        vm.Lines.CollectionChanged += (_, e) => changes.Add(e.Action);

        // Truncated in place and written again with less than before.
        File.WriteAllText(path, Entry("INF", "fresh") + "\n");
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.Lines.Select(l => l.Text).ShouldBe([Entry("INF", "fresh")]);
        changes.ShouldContain(NotifyCollectionChangedAction.Reset);
    }

    [Fact]
    public async Task Refresh_NewerLogFile_SwitchesToItAndReplacesTheLines()
    {
        using var dir = new TempLogDir();
        var older = dir.Write("service-20261007.log", Entry("INF", "yesterday"));
        File.SetLastWriteTimeUtc(older, new DateTime(2026, 10, 7, 12, 0, 0, DateTimeKind.Utc));
        var vm = new LogViewModel(dir.Path);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.CurrentFile.ShouldBe(older);

        var newer = dir.Write("service-20261008.log", Entry("INF", "today"));
        File.SetLastWriteTimeUtc(newer, new DateTime(2026, 10, 8, 0, 0, 1, DateTimeKind.Utc));
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.CurrentFile.ShouldBe(newer);
        vm.Lines.Select(l => l.Text).ShouldBe([Entry("INF", "today")]);
    }

    [Fact]
    public async Task Refresh_MoreLinesThanTheCap_KeepsTheNewestAndSaysOlderOnesAreOmitted()
    {
        using var dir = new TempLogDir();
        var count = LogViewModel.MaxLines + 500;
        dir.Write("service-20261008.log", Enumerable.Range(1, count).Select(i => Entry("INF", $"line {i}")).ToArray());
        var vm = new LogViewModel(dir.Path);

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.Lines.Count.ShouldBe(LogViewModel.MaxLines);
        vm.Lines[0].Text.ShouldEndWith("line 501");
        vm.Lines[^1].Text.ShouldEndWith($"line {count}");
        vm.Status.ShouldContain("古い行は省略");
    }

    [Fact]
    public async Task Refresh_AppendPastTheCap_DropsTheOldestLines()
    {
        using var dir = new TempLogDir();
        var path = dir.Write(
            "service-20261008.log",
            Enumerable.Range(1, LogViewModel.MaxLines - 1).Select(i => Entry("INF", $"line {i}")).ToArray());
        var vm = new LogViewModel(dir.Path);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.Lines.Count.ShouldBe(LogViewModel.MaxLines - 1);

        dir.Append(path, Enumerable.Range(LogViewModel.MaxLines, 5).Select(i => Entry("INF", $"line {i}")).ToArray());
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.Lines.Count.ShouldBe(LogViewModel.MaxLines);
        vm.Lines[0].Text.ShouldEndWith("line 5");
        vm.Lines[^1].Text.ShouldEndWith($"line {LogViewModel.MaxLines + 4}");
        vm.Status.ShouldContain("古い行は省略");
    }

    [Fact]
    public async Task Refresh_BurstOfAppendedLines_EndsWithTheSameListAsAddingThemOneByOne()
    {
        using var dir = new TempLogDir();
        var path = dir.Write(
            "service-20261008.log",
            Enumerable.Range(1, 100).Select(i => Entry("INF", $"line {i}")).ToArray());
        var vm = new LogViewModel(dir.Path);
        await vm.RefreshCommand.ExecuteAsync(null);

        dir.Append(path, Enumerable.Range(101, 400).Select(i => Entry("INF", $"line {i}")).ToArray());
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.Lines.Count.ShouldBe(500);
        vm.Lines.Select(l => l.Text).ShouldBe(
            Enumerable.Range(1, 500).Select(i => Entry("INF", $"line {i}")));
    }

    [Fact]
    public async Task Refresh_MissingFolder_ShowsAJapaneseMessageWithThePath_NotAnException()
    {
        using var dir = new TempLogDir();
        var missing = Path.Combine(dir.Path, "no-such-folder");
        var vm = new LogViewModel(missing);

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.HasProblem.ShouldBeTrue();
        vm.ProblemMessage.ShouldContain("ログ ファイルが見つかりません");
        vm.ProblemMessage.ShouldContain(missing);
        vm.ProblemMessage.ShouldNotContain("Exception");
        vm.Lines.ShouldBeEmpty();
    }

    [Fact]
    public async Task Refresh_FolderWithoutLogFiles_ShowsNotFound_AndRecoversWhenTheFileAppears()
    {
        using var dir = new TempLogDir();
        dir.Write("diag-20261008.jsonl", "{}");
        var vm = new LogViewModel(dir.Path);

        await vm.RefreshCommand.ExecuteAsync(null);
        vm.HasProblem.ShouldBeTrue();
        vm.ProblemMessage.ShouldContain("ログ ファイルが見つかりません");

        dir.Write("service-20261008.log", Entry("INF", "up"));
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.HasProblem.ShouldBeFalse();
        vm.ProblemMessage.ShouldBeEmpty();
        vm.Lines.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Refresh_LogFileDeleted_ClearsTheLinesInsteadOfShowingStaleOnes()
    {
        using var dir = new TempLogDir();
        var path = dir.Write("service-20261008.log", Entry("INF", "one"));
        var vm = new LogViewModel(dir.Path);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.Lines.Count.ShouldBe(1);

        File.Delete(path);
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.HasProblem.ShouldBeTrue();
        vm.Lines.ShouldBeEmpty();
        vm.CurrentFile.ShouldBeNull();
    }

    [Fact]
    public async Task Refresh_AccessDenied_SaysSoInJapanese_WithThePath()
    {
        using var dir = new TempLogDir();
        var path = dir.Write("service-20261008.log", Entry("INF", "secret"));
        var vm = new LogViewModel(dir.Path);
        var rule = new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        security.AddAccessRule(rule);
        info.SetAccessControl(security);
        try
        {
            await vm.RefreshCommand.ExecuteAsync(null);

            vm.HasProblem.ShouldBeTrue();
            vm.ProblemMessage.ShouldContain("ログ ファイルを読み取る権限がありません");
            vm.ProblemMessage.ShouldContain(path);
            vm.ProblemMessage.ShouldNotContain("Exception");
            vm.Lines.ShouldBeEmpty();
        }
        finally
        {
            security = info.GetAccessControl();
            security.RemoveAccessRule(rule);
            info.SetAccessControl(security);
        }
    }

    [Fact]
    public async Task Refresh_FileLockedByAnotherProcess_KeepsTheLinesButMarksThemNotCurrent_ThenRecovers()
    {
        using var dir = new TempLogDir();
        using var _ = AppErrorLog.UseDirectory(Path.Combine(dir.Path, "app-logs"));
        var path = dir.Write("service-20261008.log", Entry("INF", "one"), Entry("INF", "two"));
        var vm = new LogViewModel(dir.Path);
        await vm.RefreshCommand.ExecuteAsync(null);

        var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            await vm.RefreshCommand.ExecuteAsync(null);

            vm.HasProblem.ShouldBeTrue();
            vm.ProblemMessage.ShouldContain("ログ ファイルを読み取れませんでした");
            vm.ProblemMessage.ShouldContain(path);
            vm.ProblemMessage.ShouldNotContain("Exception");
            vm.Lines.Count.ShouldBe(2);
            vm.Status.ShouldContain("最新ではありません");
        }
        finally
        {
            locked.Dispose();
        }

        dir.Append(path, Entry("INF", "three"));
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.HasProblem.ShouldBeFalse();
        vm.Lines.Count.ShouldBe(3);
        vm.Status.ShouldNotContain("最新ではありません");
    }

    [Fact]
    public async Task Refresh_ServiceKeepsTheFileOpenForWriting_StillReadable()
    {
        using var dir = new TempLogDir();
        var path = Path.Combine(dir.Path, "service-20261008.log");
        // Like Serilog (shared: true): the writer keeps the file open with delete sharing.
        using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var bytes = Encoding.UTF8.GetBytes(Entry("INF", "live") + "\n");
        writer.Write(bytes, 0, bytes.Length);
        writer.Flush();
        var vm = new LogViewModel(dir.Path);

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.HasProblem.ShouldBeFalse();
        vm.Lines.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Description_NamesTheFileTheUpdateIntervalAndTheAppLog_AndDoesNotOverstate()
    {
        using var dir = new TempLogDir();
        var vm = new LogViewModel(dir.Path);
        vm.Description.ShouldContain(Path.Combine(dir.Path, "service-*.log"));

        var path = dir.Write("service-20261008.log", Entry("INF", "one"));
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.Description.ShouldContain(path);
        vm.Description.ShouldContain("2 秒ごと");
        vm.Description.ShouldContain($"{LogViewModel.MaxLines:N0} 行");
        vm.Description.ShouldContain(Path.Combine(AppErrorLog.Directory, "app-*.log"));

        // Judge only the wording: the temp folder name is a random GUID that
        // can itself contain "500".
        var wording = vm.Description.Replace(dir.Path, "<dir>").Replace(AppErrorLog.Directory, "<app-log>");
        wording.ShouldNotContain("Mini Log");
        wording.ShouldNotContain("500");
    }

    [Fact]
    public void CopyAll_WithoutLines_SaysSo_WithoutTouchingTheClipboard()
    {
        var vm = new LogViewModel(Path.Combine(Path.GetTempPath(), "otak-kvm-logtest-none"));

        vm.CopyAllCommand.Execute(null);

        vm.Notice.ShouldBe("コピーする行がありません。");
    }

    [Fact]
    public void OpenFolder_MissingFolder_SaysSo_WithoutStartingAnything()
    {
        var missing = Path.Combine(Path.GetTempPath(), "otak-kvm-logtest-" + Guid.NewGuid().ToString("N"));
        var vm = new LogViewModel(missing);

        vm.OpenFolderCommand.Execute(null);

        vm.Notice.ShouldBe($"ログ フォルダーが見つかりません: {missing}");
    }

    // ---- the page itself ---------------------------------------------------------

    [Fact]
    public void LogView_LoadsItsXaml_WithTheJapaneseTitle()
    {
        var (title, hasList) = OnStaThread(() =>
        {
            var page = new LogView();
            return (page.Title, page.FindName("LogList") is System.Windows.Controls.ListBox);
        });

        title.ShouldBe("ログ");
        hasList.ShouldBeTrue();
    }

    // ---- helpers -----------------------------------------------------------------

    private static string Entry(string level, string message) =>
        $"2026-10-08 12:00:00.000 +09:00 [{level}] {message}";

    // Test classes run in parallel. Two STA threads creating WPF elements at the
    // same time can deadlock inside WPF's type initializers and its shared BAML
    // schema lock (ScrollViewer/ContentPresenter static constructors against
    // WpfSharedBamlSchemaContext), which hung the whole test run. Every caller
    // goes through this gate, so only one STA thread touches WPF at a time.
    private static readonly Lock StaGate = new();

    /// <summary>Runs <paramref name="work"/> on a fresh STA thread, one caller at a time.</summary>
    internal static T OnStaThread<T>(Func<T> work)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        lock (StaGate)
        {
            thread.Start();
            thread.Join();
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return result;
    }

    /// <summary>A unique folder under the system temp path, deleted on dispose.</summary>
    private sealed class TempLogDir : IDisposable
    {
        public TempLogDir()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "otak-kvm-logtest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string Write(string fileName, params string[] lines)
        {
            var file = System.IO.Path.Combine(Path, fileName);
            File.WriteAllText(file, string.Concat(lines.Select(l => l + "\n")), new UTF8Encoding(false));
            return file;
        }

        public void Append(string file, params string[] lines) =>
            File.AppendAllText(file, string.Concat(lines.Select(l => l + "\n")), new UTF8Encoding(false));

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: a leftover folder under %TEMP% is harmless.
            }
        }
    }
}
