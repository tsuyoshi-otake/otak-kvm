using System.Windows;
using System.Windows.Controls;
using H.NotifyIcon;

namespace OtakKvm.App;

/// <summary>
/// Owns the lifetime of the single <see cref="TaskbarIcon"/>. Inspired by
/// MWB's frmScreen pattern — one persistent tray icon that mutates its
/// tooltip and context menu to reflect service state. Icon assets and
/// connection-state glyph swapping are TODOs tracked in docs/DESIGN.md §10.
/// </summary>
internal sealed class TrayHost : IDisposable
{
    private readonly App _app;
    private readonly MainWindow _mainWindow;
    private readonly TaskbarIcon _icon;

    public TrayHost(App app, MainWindow mainWindow)
    {
        _app = app;
        _mainWindow = mainWindow;

        _icon = new TaskbarIcon
        {
            ToolTipText = "otak-kvm (disconnected)",
            NoLeftClickDelay = true,
            ContextMenu = BuildMenu(),
        };

        _icon.TrayLeftMouseUp += (_, _) => _app.ShowMainWindow();

        // TODO: set _icon.IconSource from branded .ico once design assets land.
        _icon.ForceCreate();
    }

    private ContextMenu BuildMenu()
    {
        var open = new MenuItem { Header = "otak-kvm を開く (_O)" };
        open.Click += (_, _) => _app.ShowMainWindow();

        var matrix = new MenuItem { Header = "Machine Matrix (_M)" };
        matrix.Click += (_, _) =>
        {
            _app.ShowMainWindow();
            _mainWindow.NavigateTo(nameof(Views.MatrixView));
        };

        var peers = new MenuItem { Header = "ピア一覧 (_P)" };
        peers.Click += (_, _) =>
        {
            _app.ShowMainWindow();
            _mainWindow.NavigateTo(nameof(Views.PeersView));
        };

        var exit = new MenuItem { Header = "終了 (_X)" };
        exit.Click += (_, _) => _app.ExitApplication();

        var menu = new ContextMenu();
        menu.Items.Add(open);
        menu.Items.Add(matrix);
        menu.Items.Add(peers);
        menu.Items.Add(new Separator());
        menu.Items.Add(exit);
        return menu;
    }

    public void Dispose() => _icon.Dispose();
}
