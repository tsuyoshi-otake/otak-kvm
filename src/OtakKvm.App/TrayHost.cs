using System.Windows;
using System.Windows.Controls;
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
internal sealed class TrayHost : IDisposable
{
    private readonly App _app;
    private readonly MainWindow _mainWindow;
    private readonly TaskbarIcon _icon;
    private readonly DispatcherTimer _poll;
    private int _lastPeerCount = -1;
    private bool _disposed;

    public TrayHost(App app, MainWindow mainWindow)
    {
        _app = app;
        _mainWindow = mainWindow;

        _icon = new TaskbarIcon
        {
            ToolTipText = "otak-kvm (接続確認中…)",
            NoLeftClickDelay = true,
            ContextMenu = BuildMenu(),
        };
        _icon.TrayLeftMouseUp += (_, _) => _app.ShowMainWindow();

        // TODO: set _icon.IconSource from branded .ico once design assets land.
        _icon.ForceCreate();

        _poll = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        _poll.Tick += async (_, _) => await PollServiceStateAsync();
        _poll.Start();
        _ = PollServiceStateAsync();   // kick once at startup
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
            var tip = state.Peers.Count > 0
                ? $"otak-kvm — {state.SelfName}: {state.Peers.Count} peer(s)"
                : $"otak-kvm — {state.SelfName}: listening";
            _icon.ToolTipText = tip;

            if (_lastPeerCount != state.Peers.Count && _lastPeerCount >= 0)
            {
                ShowNotification(
                    "otak-kvm",
                    state.Peers.Count > _lastPeerCount
                        ? $"ピア接続: {state.Peers.Count} 台接続中"
                        : $"ピア切断: {state.Peers.Count} 台接続中");
            }

            _lastPeerCount = state.Peers.Count;
        }
        catch
        {
            _icon.ToolTipText = "otak-kvm (サービス未起動)";
            _lastPeerCount = -1;
        }
    }

    private void ShowNotification(string title, string message)
    {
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
        _icon.Dispose();
    }
}
