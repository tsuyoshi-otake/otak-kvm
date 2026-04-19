using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using H.NotifyIcon;
using OtakKvm.Ipc;

namespace OtakKvm.App;

/// <summary>
/// Owns the lifetime of the single <see cref="TaskbarIcon"/>. Inspired by
/// MWB's frmScreen pattern — one persistent tray icon that mutates its
/// tooltip to reflect service state, polls the Service over IPC on a
/// 5-second cadence, and invokes the <see cref="MainWindow"/> on click.
/// </summary>
internal enum TrayState
{
    Disconnected,
    Connecting,
    Connected,
    Error,
}

internal sealed class TrayHost : IDisposable
{
    private readonly App _app;
    private readonly MainWindow _mainWindow;
    private readonly TaskbarIcon _icon;
    private readonly DispatcherTimer _poll;
    private int _lastPeerCount = -1;
    private TrayState _lastState = TrayState.Disconnected;
    private bool _disposed;
    private OtakKvmServiceClient? _pushClient;
    private CancellationTokenSource? _pushCts;

    public TrayHost(App app, MainWindow mainWindow)
    {
        _app = app;
        _mainWindow = mainWindow;

        _icon = new TaskbarIcon
        {
            ToolTipText = "otak-kvm (接続確認中…)",
            NoLeftClickDelay = true,
            ContextMenu = BuildMenu(),
            IconSource = new BitmapImage(new Uri(
                "pack://application:,,,/Assets/app.ico", UriKind.Absolute)),
        };
        _icon.TrayLeftMouseUp += (_, _) => _app.ShowMainWindow();

        _icon.ForceCreate();

        _poll = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        _poll.Tick += async (_, _) => await PollServiceStateAsync();
        _poll.Start();
        _ = PollServiceStateAsync();   // kick once at startup

        _pushCts = new CancellationTokenSource();
        _ = MaintainPushClientAsync(_pushCts.Token);
    }

    private async Task MaintainPushClientAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await OtakKvmServiceClient.ConnectAsync(
                    connectTimeout: TimeSpan.FromSeconds(2), ct: ct);
                client.HotkeyFired += OnHotkeyFired;
                _pushClient = client;
                await client.PingAsync(ct);

                while (!ct.IsCancellationRequested)
                {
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
                    try { await old.DisposeAsync(); } catch { }
                    _pushClient = null;
                }
            }

            try { await Task.Delay(TimeSpan.FromSeconds(3), ct); }
            catch (OperationCanceledException) { return; }
        }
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
                    _app.Shutdown();
                    break;
            }
        });
    }

    private async Task PollServiceStateAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(1));
            var state = await client.GetStateAsync();
            var newState = state.Peers.Count > 0 ? TrayState.Connected : TrayState.Connecting;
            var activeLabel = state.ActiveProfile is not null
                ? $" [{state.ActiveProfile}]"
                : string.Empty;
            var tip = state.Peers.Count > 0
                ? $"otak-kvm — {state.SelfName}{activeLabel}: {state.Peers.Count} peer(s)"
                : $"otak-kvm — {state.SelfName}{activeLabel}: listening";
            _icon.ToolTipText = tip;

            if (_lastPeerCount != state.Peers.Count && _lastPeerCount >= 0)
            {
                ShowNotification(
                    NotificationCategory.PeerState,
                    "otak-kvm",
                    state.Peers.Count > _lastPeerCount
                        ? $"ピア接続: {state.Peers.Count} 台接続中"
                        : $"ピア切断: {state.Peers.Count} 台接続中");
            }

            _lastPeerCount = state.Peers.Count;
            UpdateTrayState(newState);
        }
        catch
        {
            _icon.ToolTipText = "otak-kvm (サービス未起動)";
            _lastPeerCount = -1;
            UpdateTrayState(TrayState.Error);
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
        var (r, g, b) = state switch
        {
            TrayState.Connected => (30, 160, 60),   // green
            TrayState.Connecting => (230, 180, 30), // amber
            TrayState.Error => (210, 50, 50),       // red
            _ => (140, 140, 140),                   // grey
        };

        using var bmp = new System.Drawing.Bitmap(32, 32);
        using (var gfx = System.Drawing.Graphics.FromImage(bmp))
        {
            gfx.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            gfx.Clear(System.Drawing.Color.Transparent);
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(r, g, b));
            gfx.FillEllipse(brush, 2, 2, 28, 28);
            using var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(40, 40, 40), 2);
            gfx.DrawEllipse(pen, 2, 2, 28, 28);
        }

        var cacheDir = Path.Combine(Path.GetTempPath(), "otak-kvm-tray");
        Directory.CreateDirectory(cacheDir);
        var path = Path.Combine(cacheDir, $"{state}.ico");

        var hIcon = bmp.GetHicon();
        try
        {
            using var icon = System.Drawing.Icon.FromHandle(hIcon);
            using var fs = File.Create(path);
            icon.Save(fs);
        }
        finally
        {
            DestroyIcon(hIcon);
        }

        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.UriSource = new Uri(path, UriKind.Absolute);
        img.EndInit();
        img.Freeze();
        _iconCache[state] = img;
        return img;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    internal enum NotificationCategory
    {
        PeerState,
        PairingSuccess,
        ClipboardReceived,
        ClipboardSent,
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

    private ContextMenu BuildMenu()
    {
        var open = new MenuItem { Header = "otak-kvm を開く (_O)" };
        open.Click += (_, _) => _app.ShowMainWindow();

        var general = new MenuItem { Header = "全般 (_G)" };
        general.Click += (_, _) =>
        {
            _app.ShowMainWindow();
            _mainWindow.NavigateTo(nameof(Views.GeneralView));
        };

        var peers = new MenuItem { Header = "ピア一覧 (_P)" };
        peers.Click += (_, _) =>
        {
            _app.ShowMainWindow();
            _mainWindow.NavigateTo(nameof(Views.PeersView));
        };

        var matrix = new MenuItem { Header = "Machine Matrix (_M)" };
        matrix.Click += (_, _) =>
        {
            _app.ShowMainWindow();
            _mainWindow.NavigateTo(nameof(Views.MatrixView));
        };

        var exit = new MenuItem { Header = "終了 (_X)" };
        exit.Click += (_, _) => _app.ExitApplication();

        var menu = new ContextMenu();
        menu.Items.Add(open);
        menu.Items.Add(new Separator());
        menu.Items.Add(general);
        menu.Items.Add(peers);
        menu.Items.Add(matrix);
        menu.Items.Add(new Separator());
        menu.Items.Add(exit);
        return menu;
    }

    public void Dispose()
    {
        _disposed = true;
        _poll.Stop();
        _pushCts?.Cancel();
        _pushCts?.Dispose();
        _icon.Dispose();
    }
}
