using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace OtakKvm.App.Updates;

/// <summary>What <see cref="AppUpdater"/> needs from the outside; tests replace it.</summary>
internal interface IUpdateSource
{
    Task<string?> GetLatestAsync(CancellationToken ct);

    Task<FileStream> DownloadAsync(AvailableUpdate update, string path, IProgress<double> progress, CancellationToken ct);
}

/// <summary>
/// Finds a newer release and installs it when the user says so (#86). The
/// tray owns the one instance for the app's lifetime and calls
/// <see cref="OnPoll"/>; the About page and the tray menu show it. Used on the
/// dispatcher thread only. One thing runs at a time (<see cref="Phase"/>), and
/// every operation ends in <see cref="UpdatePhase.Idle"/> with
/// <see cref="StatusText"/> saying how it went.
/// <para>
/// After an install the running tray replaces itself through
/// <see cref="InstalledVersionWatch"/> (#50); this class only waits for the
/// installer and removes its file.
/// </para>
/// </summary>
internal sealed partial class AppUpdater : ObservableObject, IDisposable
{
    private readonly Version? _current;
    private readonly IUpdateSource _source;
    private readonly UpdateFolder _folder;
    private readonly Func<string, Task<(InstallResult Result, int Code)>> _install;
    private readonly TimeProvider _time;
    private readonly UpdateSchedule _schedule;
    private readonly CancellationTokenSource _exit = new();
    private Version? _announced;
    private bool _automaticCheckFailing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(IsInstalling))]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(InstallCommand))]
    private UpdatePhase _phase;

    /// <summary>The newer release that was found; null when this build is the newest known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdate), nameof(InstallText))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    private AvailableUpdate? _available;

    [ObservableProperty] private string _statusText = "まだ確認していません。";

    /// <summary>Look for updates without being asked. Kept for the next start.</summary>
    [ObservableProperty] private bool _checkAutomatically;

    public AppUpdater(
        Version? current,
        IUpdateSource source,
        UpdateFolder folder,
        Func<string, Task<(InstallResult Result, int Code)>> install,
        TimeProvider? time = null)
    {
        _current = current;
        _source = source;
        _folder = folder;
        _install = install;
        _time = time ?? TimeProvider.System;
        _schedule = new UpdateSchedule(_time);
        _checkAutomatically = folder.ReadCheckAutomatically();
        folder.DeleteInstallers();
    }

    /// <summary>The updater of the running app.</summary>
    public static AppUpdater ForThisApp() => new(
        LatestRelease.ParseBuildVersion(
            InstalledVersionWatch.ReadInformationalVersion(typeof(AppUpdater).Assembly.Location)),
        new GitHubReleases(),
        UpdateFolder.ForThisUser(),
        MsiInstaller.InstallAsync);

    /// <summary>A newer release was found for the first time in this process.</summary>
    public event EventHandler<AvailableUpdate>? UpdateFound;

    public bool IsBusy => Phase != UpdatePhase.Idle;

    /// <summary>The installer runs. The tray must not replace itself before it is over.</summary>
    public bool IsInstalling => Phase == UpdatePhase.Installing;

    public bool HasUpdate => Available is not null;

    public string InstallText => Available is { } update ? $"v{update.Version} に更新" : "更新";

    /// <summary>Called on every tray poll; starts a check when one is due.</summary>
    public void OnPoll()
    {
        if (CheckAutomatically && _current is not null && !IsBusy && _schedule.IsDue)
        {
            _ = LookForUpdateAsync(asked: false);
        }
    }

    private bool CanCheck() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private Task CheckAsync() => LookForUpdateAsync(asked: true);

    private async Task LookForUpdateAsync(bool asked)
    {
        if (_current is null)
        {
            StatusText = "この otak-kvm のバージョンが分からないため、確認できません。";
            return;
        }

        if (_schedule.IsBlocked)
        {
            StatusText = BlockedText();
            return;
        }

        var before = StatusText;
        Phase = UpdatePhase.Checking;
        StatusText = "新しいバージョンを確認しています…";
        try
        {
            var json = await _source.GetLatestAsync(_exit.Token);
            var update = json is null ? null : LatestRelease.FindUpdate(json, _current);
            _schedule.Succeeded();
            _automaticCheckFailing = false;
            Available = update;
            StatusText = update is null
                ? $"最新のバージョンです（{_time.GetLocalNow():H:mm} に確認）。"
                : $"v{update.Version} を利用できます。";
            if (update is not null && update.Version != _announced)
            {
                _announced = update.Version;
                UpdateFound?.Invoke(this, update);
            }
        }
        catch (Exception ex)
        {
            if (_exit.IsCancellationRequested)
            {
                return;
            }

            _schedule.Failed((ex as GitHubBusyException)?.RetryAt);

            // Nobody asked, so an offline PC gets no message, and one log
            // entry per outage instead of one an hour.
            StatusText = asked ? CheckFailureText(ex) : before;
            if (asked || !_automaticCheckFailing)
            {
                AppErrorLog.Write("update check", ex);
            }

            _automaticCheckFailing = true;
        }
        finally
        {
            Phase = UpdatePhase.Idle;
        }
    }

    private bool CanInstall() => HasUpdate && !IsBusy;

    /// <summary>Download, check and install <see cref="Available"/>.</summary>
    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync()
    {
        if (Available is not { } update)
        {
            return;
        }

        string? msi = null;
        Phase = UpdatePhase.Downloading;
        try
        {
            ShowProgress(update, 0);
            msi = _folder.PrepareFor(update);
            var progress = new Progress<double>(done =>
            {
                // Reports are posted; one can arrive after the download ended.
                if (Phase == UpdatePhase.Downloading)
                {
                    ShowProgress(update, done);
                }
            });

            // Held open until the installer is done: see DownloadAsync.
            await using var held = await _source.DownloadAsync(update, msi, progress, _exit.Token);
            Phase = UpdatePhase.Installing;
            StatusText = $"v{update.Version} をインストールしています。Windows の確認が出たら「はい」を選んでください。";
            var (result, code) = await _install(msi);
            if (result is InstallResult.Installed or InstallResult.InstalledNeedsReboot)
            {
                Available = null;
            }

            StatusText = DescribeInstall(result, code);
        }
        catch (Exception ex)
        {
            if (_exit.IsCancellationRequested)
            {
                return;
            }

            StatusText = InstallFailureText(ex);
            AppErrorLog.Write("update install", ex);
        }
        finally
        {
            if (msi is not null)
            {
                UpdateFolder.TryDelete(msi);
            }

            Phase = UpdatePhase.Idle;
        }
    }

    partial void OnCheckAutomaticallyChanged(bool value)
    {
        try
        {
            _folder.WriteCheckAutomatically(value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = "自動確認の設定を保存できませんでした。次に起動すると元に戻ります。";
            AppErrorLog.Write("update setting", ex);
        }
    }

    private void ShowProgress(AvailableUpdate update, double done) =>
        StatusText = $"v{update.Version} をダウンロードしています（{(int)(done * 10) * 10}%）…";

    private string BlockedText() =>
        _schedule.BlockedUntil is { } until
            ? $"GitHub の利用制限に達しました。{TimeZoneInfo.ConvertTime(until, _time.LocalTimeZone):H:mm} 以降にもう一度確認してください。"
            : "GitHub の利用制限に達しました。しばらくしてからもう一度確認してください。";

    private string CheckFailureText(Exception ex) => ex switch
    {
        GitHubBusyException => BlockedText(),
        UnusableReleaseException => "最新のリリースの内容を確認できませんでした。時間をおいてもう一度確認してください。",
        _ => "GitHub に接続できませんでした。ネットワークを確認してください。",
    };

    private static string InstallFailureText(Exception ex) => ex switch
    {
        DamagedDownloadException => "ダウンロードしたファイルが正しくないため、インストールしませんでした。もう一度お試しください。",
        GitHubBusyException or HttpRequestException or TimeoutException =>
            "ダウンロードできませんでした。ネットワークを確認してください。",
        IOException or UnauthorizedAccessException =>
            "更新のファイルを保存できませんでした。ディスクの空き容量を確認してください。",
        _ => "更新できませんでした。もう一度お試しください。",
    };

    private static string DescribeInstall(InstallResult result, int code) => result switch
    {
        InstallResult.Installed => "更新しました。まもなく新しいバージョンに切り替わります。",
        InstallResult.InstalledNeedsReboot => "更新しました。Windows を再起動すると完了します。",
        InstallResult.Cancelled => "更新を中止しました。今のバージョンのまま使えます。",
        InstallResult.AnotherInstallRunning => "ほかのインストールが実行中です。終わってからもう一度お試しください。",
        _ => $"インストールできませんでした（コード {code}）。",
    };

    public void Dispose() => _exit.Cancel();
}

/// <summary>What <see cref="AppUpdater"/> is doing.</summary>
internal enum UpdatePhase
{
    Idle,
    Checking,
    Downloading,
    Installing,
}
