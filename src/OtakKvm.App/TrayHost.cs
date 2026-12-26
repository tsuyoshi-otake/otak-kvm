using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using H.NotifyIcon;
using OtakKvm.App.ClipboardSharing;
using OtakKvm.App.Updates;
using OtakKvm.App.ViewModels;
using OtakKvm.Core.Runtime;
using OtakKvm.Ipc;

namespace OtakKvm.App;

/// <summary>
/// Owns the lifetime of the single <see cref="TaskbarIcon"/>. Inspired by
/// MWB's frmScreen pattern — one persistent tray icon that mutates its
/// tooltip to reflect service state, polls the Service over IPC on a
/// 5-second cadence, and invokes the <see cref="MainWindow"/> on click.
/// What it shows comes from <see cref="TrayStatus"/>.
/// </summary>
internal sealed class TrayHost : IDisposable
{
    private readonly App _app;
    private readonly TaskbarIcon _icon;
    private readonly AppUpdater _updater;
    private MenuItem _statusItem = null!;
    private MenuItem _updateItem = null!;
    private readonly DispatcherTimer _poll;
    private IReadOnlyList<PeerSnapshot>? _lastPeers;
    private IReadOnlyList<TrayProblem>? _lastProblems;
    private TrayState _lastState = TrayState.Disconnected;
    private bool _polling;
    private bool _pollFailing;
    private bool _exitPromptOpen;
    private bool _disposed;
    private OtakKvmServiceClient? _pushClient;
    private CancellationTokenSource? _pushCts;
    private readonly ClipboardSync _clipboardSync;
    private ClipboardChangeListener? _clipboardListener;
    private readonly InstalledVersionWatch _versionWatch = InstalledVersionWatch.ForThisApp();
    private readonly RuntimeRemovalRelaunch _runtimeRelaunch;

    public TrayHost(App app, AppUpdater updater)
    {
        _app = app;
        _updater = updater;
        _runtimeRelaunch = new RuntimeRemovalRelaunch(
            SharedFrameworkWatch.ForThisProcess(WindowsInstallerActivity.IsRunning).Check,
            () => app.Dispatcher.BeginInvoke(app.RelaunchOnInstalledRuntime));

        _icon = new TaskbarIcon
        {
            ToolTipText = TrayStatus.CheckingTooltip,
            NoLeftClickDelay = true,
            ContextMenu = BuildMenu(),
            IconSource = BuildStateIcon(TrayState.Disconnected),
        };
        TrayIconClicks.Attach(_icon, () => _app.ShowMainWindow());

        _icon.ForceCreate();

        _updater.PropertyChanged += OnUpdaterChanged;
        _updater.UpdateFound += OnUpdateFound;

        _poll = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        _poll.Tick += (_, _) => RelaunchIfUpdated();
        _poll.Tick += (_, _) => _updater.OnPoll();
        _poll.Tick += async (_, _) => await PollServiceStateAsync();
        _poll.Start();
        _ = PollServiceStateAsync();   // kick once at startup

        _clipboardSync = new ClipboardSync(
            UserClipboard.ReadAsync,
            UserClipboard.WriteAsync,
            PublishClipboardAsync);
        try
        {
            _clipboardListener = new ClipboardChangeListener();
            _clipboardListener.Changed += (_, _) => RunClipboardStep("clipboard publish", _clipboardSync.OnLocalClipboardChangedAsync);
        }
        catch (Exception ex)
        {
            // Without the listener only the local-to-peer direction is lost.
            AppErrorLog.Write("clipboard listener", ex);
        }

        _pushCts = new CancellationTokenSource();
        _ = MaintainPushClientAsync(_pushCts.Token);
    }

    private async Task MaintainPushClientAsync(CancellationToken ct)
    {
        // A Service that is down or restarting is retried with growing,
        // jittered delays instead of every 3 s forever; a connection that
        // answered a ping resets the delay.
        var backoff = new OtakKvm.Core.ExponentialBackoff(
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await ServiceConnection.ConnectAsync(ct);
                client.HotkeyFired += OnHotkeyFired;
                client.ClipboardTextReceived += OnClipboardTextReceived;
                client.ClipboardImageReceived += OnClipboardImageReceived;
                client.LinkChanged += OnLinkChanged;
                _pushClient = client;
                await client.PingAsync(ct);
                backoff.Reset();

                // An install stops and starts the Service, so a new
                // connection is when a newer build may be on disk (#50).
                _versionWatch.ServiceConnected();

                while (!ct.IsCancellationRequested)
                {
                    // A timed-out ping leaves the connection unusable (the
                    // Service answers requests in order), so any failure
                    // drops it and the outer loop opens a fresh one.
                    try { await client.PingAsync(ct); }
                    catch { break; }
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
            }
            catch (OperationCanceledException) { return; }
            catch { /* reconnect after delay */ }
            finally
            {
                if (_pushClient is { } old)
                {
                    old.HotkeyFired -= OnHotkeyFired;
                    old.ClipboardTextReceived -= OnClipboardTextReceived;
                    old.ClipboardImageReceived -= OnClipboardImageReceived;
                    old.LinkChanged -= OnLinkChanged;
                    try { await old.DisposeAsync(); } catch { }
                    _pushClient = null;
                }
            }

            try { await Task.Delay(backoff.NextDelay(), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private Task<bool> PublishClipboardAsync(ClipboardContent content)
    {
        var client = _pushClient
            ?? throw new ServiceUnavailableException("No push connection to the Service.");
        return content switch
        {
            ClipboardText text => client.PublishClipboardTextAsync(text.Text),
            ClipboardImage image => client.PublishClipboardImageAsync(image.Png),
            _ => throw new ArgumentOutOfRangeException(nameof(content)),
        };
    }

    private void OnClipboardTextReceived(object? sender, ClipboardTextReceivedEventArgs e) =>
        ApplyFromPeer(new ClipboardText(e.Text));

    private void OnClipboardImageReceived(object? sender, ClipboardImageReceivedEventArgs e) =>
        ApplyFromPeer(new ClipboardImage(e.Png));

    private void ApplyFromPeer(ClipboardContent content)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
            RunClipboardStep("clipboard apply", () => _clipboardSync.ApplyRemoteAsync(content)));
    }

    private static async void RunClipboardStep(string context, Func<Task<bool>> step)
    {
        // Fire-and-forget from UI events: a failure is recorded, never thrown
        // into the dispatcher. The message never contains clipboard content.
        try { await step(); }
        catch (Exception ex) { AppErrorLog.Write(context, ex); }
    }

    private void OnLinkChanged(object? sender, EventArgs e)
    {
        // A link went up or down, or a listener reported: read the state now
        // instead of on the next tick. A poll already running is not stacked;
        // the next tick picks up anything it missed.
        Application.Current?.Dispatcher.BeginInvoke(() => _ = PollServiceStateAsync());
    }

    private void OnHotkeyFired(object? sender, HotkeyFiredEventArgs e)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            switch (e.Action)
            {
                case "ShowSettings":
                    _app.ShowMainWindow();
                    break;
                case "ExitApp":
                    // The hotkey is a deliberate chord; no confirmation.
                    _app.ExitApplication();
                    break;
            }
        });
    }

    private void OnUpdateFound(object? sender, AvailableUpdate update) =>
        ShowNotification(
            NotificationCategory.Update,
            "otak-kvm の更新",
            $"v{update.Version} を利用できます。トレイのメニューか「バージョン情報」から更新できます。");

    private void OnUpdaterChanged(object? sender, PropertyChangedEventArgs e) => ShowUpdateItem();

    private void ShowUpdateItem()
    {
        _updateItem.Header = _updater.InstallText + " (_U)";
        _updateItem.Visibility = _updater.HasUpdate ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RelaunchIfUpdated()
    {
        // While our own update installs, wait for the installer to end: it
        // still reads the file this process keeps locked (#86).
        if (_disposed || _updater.IsInstalling)
        {
            return;
        }

        // Restart Manager neither closes nor restarts the tray in an
        // elevated or silent install (#50): run the new build ourselves.
        if (_versionWatch.ShouldRelaunch())
        {
            _app.RelaunchForUpdate();
            return;
        }

        // Microsoft Update removed the runtime this process started on (#67).
        _runtimeRelaunch.OnPoll();
    }

    /// <summary>
    /// An unexpected exception reached the dispatcher: true when the runtime
    /// this process started on was uninstalled (#67), so no message box may
    /// be shown (see <see cref="RuntimeRemovalRelaunch.OnUnexpectedException"/>).
    /// </summary>
    internal bool RuntimeWasRemoved() => _runtimeRelaunch.OnUnexpectedException();

    private async Task PollServiceStateAsync()
    {
        // A hung Service makes one poll last up to the client's call
        // timeout, longer than the timer interval; never stack polls.
        if (_disposed || _polling)
        {
            return;
        }

        _polling = true;
        try
        {
            // On the push connection when there is one (#16): a connection
            // per poll wrote two IPC log lines every 5 s.
            var state = await ServiceStateReader.ReadAsync(
                _pushClient, () => ServiceConnection.ConnectAsync());

            if (_disposed)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var problems = TrayStatus.ProblemsFor(state, now);
            SetStatusText(TrayStatus.TooltipFor(state, now));
            if (TrayStatus.DescribeChanges(_lastPeers, state.Peers) is { } change)
            {
                ShowNotification(NotificationCategory.PeerState, "otak-kvm", change);
            }

            if (TrayStatus.DescribeNewProblems(_lastProblems, problems) is { } problem)
            {
                ShowNotification(NotificationCategory.Error, "otak-kvm", problem);
            }

            _lastPeers = state.Peers;
            _lastProblems = problems;
            _pollFailing = false;
            UpdateTrayState(TrayStatus.StateFor(state, now));
        }
        catch (Exception ex)
        {
            if (_disposed)
            {
                return;
            }

            // No pipe: say whether the Service is stopped, or the agent is
            // restarting or waiting for a console session (#15). A pipe that
            // accepted but did not answer is a hung agent the launcher will
            // restart; it stays "no response".
            var outage = ex is ServiceUnavailableException
                ? ServiceOutageStatus.For(
                    ServiceControlQuery.Query(),
                    LauncherStatusFile.TryRead(LauncherStatusFile.DefaultPath),
                    DateTimeOffset.UtcNow)
                : new TrayOutage(TrayState.Error, TrayStatus.NoResponseTooltip);
            SetStatusText(outage.Tooltip);
            if (!_pollFailing
                && ex is not (ServiceUnavailableException or TimeoutException or IOException))
            {
                // Once per outage, not every 5 s. A red icon alone does not
                // mean an outage: a link problem turns it red too.
                AppErrorLog.Write("Tray status poll failed", ex);
            }

            // Forget the peers and problems: after an outage the first answer
            // is a new baseline, not a burst of toasts.
            _lastPeers = null;
            _lastProblems = null;
            _pollFailing = true;
            UpdateTrayState(outage.State);
        }
        finally
        {
            _polling = false;
        }
    }

    private void UpdateTrayState(TrayState state)
    {
        if (_lastState == state)
        {
            return;
        }

        _lastState = state;
        _icon.IconSource = BuildStateIcon(state);
    }

    private static readonly Dictionary<TrayState, BitmapImage> _iconCache = new();

    /// <summary>Where the state icons are written (per user: %TEMP%).</summary>
    private static readonly string IconDirectory = Path.Combine(Path.GetTempPath(), "otak-kvm-tray");

    private static BitmapImage BuildStateIcon(TrayState state)
    {
        if (_iconCache.TryGetValue(state, out var cached))
        {
            return cached;
        }

        // H.NotifyIcon's IconSource setter re-reads the underlying URI,
        // so a pure StreamSource-backed BitmapImage NREs. Persist each
        // state variant as a real .ico file under %TEMP% and hand back
        // a URI-backed BitmapImage pointing at it.
        var path = TrayIconRenderer.WriteStateIcon(state, IconDirectory);

        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.UriSource = new Uri(path, UriKind.Absolute);
        img.EndInit();
        img.Freeze();
        _iconCache[state] = img;
        return img;
    }

    internal enum NotificationCategory
    {
        PeerState,
        PairingSuccess,
        ClipboardReceived,
        ClipboardSent,
        Update,
        Error,
    }

    /// <summary>
    /// Master switch set from GeneralView. When false, only Error
    /// notifications fire (matches MWB's "Show clipboard/network status
    /// messages" option).
    /// </summary>
    public bool ShowStatusNotifications { get; set; } = true;

    public void ShowNotification(NotificationCategory category, string title, string message)
    {
        if (!ShowStatusNotifications && category != NotificationCategory.Error)
        {
            return;
        }

        try
        {
            _icon.ShowNotification(title, message);
        }
        catch
        {
            // Some shell states reject the notification (Focus Assist etc.).
        }
    }

    /// <summary>The status line, shown as the tooltip and as the menu's first row.</summary>
    private void SetStatusText(string text)
    {
        _icon.ToolTipText = text;
        _statusItem.Header = StatusHeader(text);
    }

    // A TextBlock, not a string: a string header turns "_" in a PC name
    // into an access key and drops it.
    private static TextBlock StatusHeader(string text) =>
        new() { Text = text.Replace("otak-kvm — ", string.Empty, StringComparison.Ordinal) };

    private ContextMenu BuildMenu()
    {
        // Read-only status row, so a right-click answers "is it connected?"
        // without opening the window.
        _statusItem = new MenuItem
        {
            Header = StatusHeader(TrayStatus.CheckingTooltip),
            IsEnabled = false,
        };

        // Shown only while an update is available. The page shows how the
        // download and the install go.
        _updateItem = new MenuItem { Command = _updater.InstallCommand };
        _updateItem.Click += (_, _) => _app.ShowMainWindow().NavigateTo(nameof(Views.AboutView));
        ShowUpdateItem();

        var open = new MenuItem { Header = "otak-kvm を開く (_O)" };
        open.Click += (_, _) => _app.ShowMainWindow();

        // Same labels as the window's menu, so "ペアリング" here opens the
        // page called ペアリング there.
        var general = PageItem("全般 (_G)", nameof(Views.GeneralView));
        var peers = PageItem("ペアリング (_P)", nameof(Views.PeersView));
        var matrix = PageItem("配置 (_L)", nameof(Views.MatrixView));

        var exit = new MenuItem { Header = "終了 (_X)" };
        exit.Click += async (_, _) => await ConfirmExitAsync();

        var menu = new ContextMenu();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(_updateItem);
        menu.Items.Add(open);
        menu.Items.Add(new Separator());
        menu.Items.Add(general);
        menu.Items.Add(peers);
        menu.Items.Add(matrix);
        menu.Items.Add(new Separator());
        menu.Items.Add(exit);
        return menu;
    }

    private MenuItem PageItem(string header, string pageName)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) =>
        {
            _app.ShowMainWindow().NavigateTo(pageName);
        };
        return item;
    }

    private async Task ConfirmExitAsync()
    {
        // The menu stays clickable while the dialog is open; one prompt.
        if (_exitPromptOpen)
        {
            return;
        }

        _exitPromptOpen = true;
        try
        {
            var confirmed = await UserPrompt.ConfirmAsync(
                "otak-kvm を終了",
                "トレイアイコンと設定画面を閉じます。otak-kvm サービスは停止しません。",
                "終了する");
            if (confirmed)
            {
                _app.ExitApplication();
            }
        }
        finally
        {
            _exitPromptOpen = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _poll.Stop();
        _updater.PropertyChanged -= OnUpdaterChanged;
        _updater.UpdateFound -= OnUpdateFound;
        _pushCts?.Cancel();
        _pushCts?.Dispose();
        _clipboardListener?.Dispose();
        _clipboardSync.Dispose();
        _icon.Dispose();

        // The state icons exist only for the tray icon just disposed; do not
        // leave them in %TEMP% after the app exits or is uninstalled (#39).
        TrayIconRenderer.DeleteStateIcons(IconDirectory);
    }
}
