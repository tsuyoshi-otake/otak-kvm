using System.Windows;
using System.Windows.Threading;
using H.NotifyIcon;
using OtakKvm.Updater;

namespace OtakKvm.App;

public partial class App : Application
{
    private TrayHost? _tray;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Velopack bootstrap MUST run before any UI. On a plain
        // `dotnet run` (not packed) it is a no-op that swallows its own
        // exception — see OtakKvmUpdaterService.AppBootstrap.
        OtakKvmUpdaterService.AppBootstrap();

        _mainWindow = new MainWindow();
        _tray = new TrayHost(this, _mainWindow);

        _ = Task.Run(async () =>
        {
            var updater = new OtakKvmUpdaterService();
            await updater.CheckAndApplyAsync().ConfigureAwait(false);
        });
    }

    internal void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    internal void ExitApplication()
    {
        _tray?.Dispose();
        _mainWindow?.Close();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        base.OnExit(e);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // TODO: route through ILogger + Serilog once wired.
        MessageBox.Show(
            e.Exception.ToString(),
            "otak-kvm",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
