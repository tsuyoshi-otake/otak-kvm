using System.IO;
using System.Net.Http;
using OtakKvm.App.Updates;
using OtakKvm.App.Views;

namespace OtakKvm.App.Tests.Updates;

public sealed class AppUpdaterTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly TempFolder _logs = new();
    private readonly IDisposable _logOverride;
    private readonly SetClock _clock = new(new DateTimeOffset(2026, 12, 26, 3, 5, 0, TimeSpan.Zero));
    private readonly FakeSource _source = new();
    private readonly List<string> _installed = [];
    private readonly List<string> _announced = [];
    private Func<Task<(InstallResult, int)>> _installer = () => Task.FromResult((InstallResult.Installed, 0));

    public AppUpdaterTests() => _logOverride = AppErrorLog.UseDirectory(_logs.Path);

    public void Dispose()
    {
        _logOverride.Dispose();
        _logs.Dispose();
        _folder.Dispose();
    }

    private AppUpdater NewUpdater(string? current = "0.1.15")
    {
        var updater = new AppUpdater(
            current is null ? null : Version.Parse(current),
            _source,
            _folder.Updates,
            msi =>
            {
                File.Exists(msi).ShouldBeTrue("the installer gets a file that is there");
                _installed.Add(Path.GetFileName(msi));
                return _installer();
            },
            _clock);
        updater.UpdateFound += (_, u) => _announced.Add(u.Version.ToString());
        return updater;
    }

    // ---- checking ---------------------------------------------------------------

    [Fact]
    public async Task ACheck_FindsANewerRelease_AndOffersIt()
    {
        using var updater = NewUpdater();
        updater.InstallCommand.CanExecute(null).ShouldBeFalse();

        await updater.CheckCommand.ExecuteAsync(null);

        updater.HasUpdate.ShouldBeTrue();
        updater.InstallText.ShouldBe("v0.1.16 に更新");
        updater.StatusText.ShouldBe("v0.1.16 を利用できます。");
        updater.InstallCommand.CanExecute(null).ShouldBeTrue();
        _installed.ShouldBeEmpty("nothing is installed without the button");
    }

    [Fact]
    public async Task ACheck_WithNothingNewer_SaysSoWithTheLocalTime()
    {
        using var updater = NewUpdater("0.1.16");
        await updater.CheckCommand.ExecuteAsync(null);
        updater.HasUpdate.ShouldBeFalse();
        updater.StatusText.ShouldBe("最新のバージョンです（12:05 に確認）。");
    }

    [Fact]
    public async Task ARelease_IsAnnouncedOnce()
    {
        using var updater = NewUpdater();
        await updater.CheckCommand.ExecuteAsync(null);
        await updater.CheckCommand.ExecuteAsync(null);
        _announced.ShouldBe(["0.1.16"]);

        _source.Latest = () => ReleaseJson.Of("0.1.17");
        await updater.CheckCommand.ExecuteAsync(null);
        _announced.ShouldBe(["0.1.16", "0.1.17"]);
    }

    [Fact]
    public void Polls_CheckAtTheStart_ThenAfterAnHour()
    {
        using var updater = NewUpdater();
        updater.OnPoll();
        updater.OnPoll();
        _source.Checks.ShouldBe(1);

        _clock.Now += TimeSpan.FromMinutes(59);
        updater.OnPoll();
        _source.Checks.ShouldBe(1);

        _clock.Now += TimeSpan.FromMinutes(7);
        updater.OnPoll();
        _source.Checks.ShouldBe(2);
    }

    [Fact]
    public void Polls_DoNotStackChecks()
    {
        using var updater = NewUpdater();
        _source.Gate = new TaskCompletionSource();
        updater.OnPoll();
        updater.OnPoll();
        _source.Checks.ShouldBe(1);
        updater.CheckCommand.CanExecute(null).ShouldBeFalse();
    }

    [Fact]
    public async Task TurnedOff_PollsCheckNothing_ButTheButtonDoes_AndItIsKept()
    {
        using (var updater = NewUpdater())
        {
            updater.CheckAutomatically.ShouldBeTrue("on unless turned off");
            updater.CheckAutomatically = false;
        }

        using var next = NewUpdater();
        next.CheckAutomatically.ShouldBeFalse();
        next.OnPoll();
        _source.Checks.ShouldBe(0);

        await next.CheckCommand.ExecuteAsync(null);
        next.HasUpdate.ShouldBeTrue();
    }

    [Fact]
    public async Task ABuildWithoutAVersion_NeverAsksGitHub()
    {
        using var updater = NewUpdater(current: null);
        updater.OnPoll();
        await updater.CheckCommand.ExecuteAsync(null);
        _source.Checks.ShouldBe(0);
        updater.StatusText.ShouldContain("バージョンが分からない");
    }

    [Fact]
    public void AnAutomaticCheckThatFails_IsSilent_AndLoggedOncePerOutage()
    {
        using var updater = NewUpdater();
        _source.Latest = () => throw new HttpRequestException("offline");
        for (var i = 0; i < 3; i++)
        {
            updater.OnPoll();
            _clock.Now += TimeSpan.FromHours(2);
        }

        _source.Checks.ShouldBe(3);
        updater.StatusText.ShouldBe("まだ確認していません。");
        updater.IsBusy.ShouldBeFalse();
        LogEntries().ShouldBe(1);
    }

    [Fact]
    public async Task AnAskedCheckThatFails_SaysWhy_AndKeepsAnUpdateFoundBefore()
    {
        using var updater = NewUpdater();
        await updater.CheckCommand.ExecuteAsync(null);
        _source.Latest = () => throw new HttpRequestException("offline");

        await updater.CheckCommand.ExecuteAsync(null);

        updater.StatusText.ShouldContain("GitHub に接続できませんでした");
        updater.HasUpdate.ShouldBeTrue();
        updater.IsBusy.ShouldBeFalse();
    }

    [Fact]
    public async Task WhileGitHubLimitsUs_AClickAsksNothing_AndSaysWhen()
    {
        using var updater = NewUpdater();
        _source.Latest = () => throw new GitHubBusyException(_clock.Now.AddMinutes(30));
        await updater.CheckCommand.ExecuteAsync(null);
        await updater.CheckCommand.ExecuteAsync(null);

        _source.Checks.ShouldBe(1);
        updater.StatusText.ShouldContain("12:35 以降");

        _clock.Now += TimeSpan.FromMinutes(31);
        _source.Latest = () => ReleaseJson.Of("0.1.16");
        await updater.CheckCommand.ExecuteAsync(null);
        updater.HasUpdate.ShouldBeTrue();
    }

    // ---- installing -------------------------------------------------------------

    private async Task<AppUpdater> WithAnUpdate()
    {
        var updater = NewUpdater();
        await updater.CheckCommand.ExecuteAsync(null);
        return updater;
    }

    [Fact]
    public async Task TheButton_InstallsTheUpdate_AndRemovesTheFile()
    {
        using var updater = await WithAnUpdate();
        var end = new TaskCompletionSource<(InstallResult, int)>();
        _installer = () => end.Task;

        var installing = updater.InstallCommand.ExecuteAsync(null);
        updater.IsInstalling.ShouldBeTrue("the tray must not replace itself yet");
        updater.StatusText.ShouldContain("「はい」");
        updater.CheckCommand.CanExecute(null).ShouldBeFalse();
        updater.InstallCommand.CanExecute(null).ShouldBeFalse();
        Should.Throw<IOException>(() => File.Delete(Path.Combine(_folder.Path, "otak-kvm-0.1.16.msi")));

        end.SetResult((InstallResult.Installed, 0));
        await installing;

        _installed.ShouldBe(["otak-kvm-0.1.16.msi"]);
        updater.HasUpdate.ShouldBeFalse();
        updater.IsBusy.ShouldBeFalse();
        updater.StatusText.ShouldContain("更新しました");
        _folder.Files.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(nameof(InstallResult.Cancelled), 1223, "中止しました")]
    [InlineData(nameof(InstallResult.AnotherInstallRunning), 1618, "ほかのインストール")]
    [InlineData(nameof(InstallResult.Failed), 1603, "コード 1603")]
    public async Task AnInstallThatDidNotHappen_SaysSo_AndCanBeTriedAgain(string result, int code, string text)
    {
        using var updater = await WithAnUpdate();
        _installer = () => Task.FromResult((Enum.Parse<InstallResult>(result), code));

        await updater.InstallCommand.ExecuteAsync(null);

        updater.StatusText.ShouldContain(text);
        updater.InstallCommand.CanExecute(null).ShouldBeTrue();
        _folder.Files.ShouldBeEmpty();
    }

    [Fact]
    public async Task ADamagedDownload_IsNeverInstalled()
    {
        using var updater = await WithAnUpdate();
        _source.DownloadFailure = new DamagedDownloadException("wrong hash");

        await updater.InstallCommand.ExecuteAsync(null);

        _installed.ShouldBeEmpty();
        updater.StatusText.ShouldContain("インストールしませんでした");
        updater.InstallCommand.CanExecute(null).ShouldBeTrue();
        LogEntries().ShouldBe(1);
    }

    [Fact]
    public void AnMsiLeftBehind_IsRemovedAtTheNextStart_AndNothingElse()
    {
        Directory.CreateDirectory(_folder.Path);
        File.WriteAllText(Path.Combine(_folder.Path, "otak-kvm-0.1.14.msi"), "old");
        File.WriteAllText(Path.Combine(_folder.Path, "mine.msi"), "mine");
        using var updater = NewUpdater();
        _folder.Files.ShouldBe(["mine.msi"]);
    }

    // ---- the page ---------------------------------------------------------------

    [Fact]
    public async Task TheAboutPage_ShowsTheUpdateButton_OnlyWhenThereIsAnUpdate()
    {
        // One updater per page: a page listens to its updater on its own thread.
        using var newest = NewUpdater("0.1.16");
        await newest.CheckCommand.ExecuteAsync(null);
        LogViewModelTests.OnStaThread(() => ButtonsOf(new AboutView(newest))).ShouldBe(["今すぐ確認"]);

        using var older = await WithAnUpdate();
        LogViewModelTests.OnStaThread(() => ButtonsOf(new AboutView(older))).ShouldBe(["今すぐ確認", "v0.1.16 に更新"]);
    }

    private static string[] ButtonsOf(AboutView view)
    {
        // Bindings are applied by a queued dispatcher operation.
        view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
        return [.. Logical(view.UpdateSection).OfType<Wpf.Ui.Controls.Button>()
            .Where(b => b.Visibility == System.Windows.Visibility.Visible)
            .Select(b => (string)b.Content)];
    }

    private static IEnumerable<object> Logical(object node) =>
        node is not System.Windows.DependencyObject parent
            ? []
            : System.Windows.LogicalTreeHelper.GetChildren(parent).Cast<object>()
                .SelectMany(child => Logical(child).Prepend(child));

    private int LogEntries() => _logs.Files.Sum(f =>
        File.ReadLines(Path.Combine(_logs.Path, f)).Count(l => l.Contains("[ERR]", StringComparison.Ordinal)));

    private sealed class FakeSource : IUpdateSource
    {
        public Func<string?> Latest { get; set; } = () => ReleaseJson.Of("0.1.16");

        public TaskCompletionSource? Gate { get; set; }

        public Exception? DownloadFailure { get; set; }

        public int Checks { get; private set; }

        public async Task<string?> GetLatestAsync(CancellationToken ct)
        {
            Checks++;
            if (Gate is { } gate)
            {
                await gate.Task.WaitAsync(ct);
            }

            return Latest();
        }

        public Task<FileStream> DownloadAsync(
            AvailableUpdate update, string path, IProgress<double> progress, CancellationToken ct)
        {
            if (DownloadFailure is { } failure)
            {
                return Task.FromException<FileStream>(failure);
            }

            File.WriteAllText(path, "msi");
            return Task.FromResult(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        }
    }
}
