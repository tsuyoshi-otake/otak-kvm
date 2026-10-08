using System.Windows;
using System.Windows.Threading;
using H.NotifyIcon;
using OtakKvm.App.ViewModels;
using OtakKvm.Updater;

namespace OtakKvm.App;

public partial class App : Application
{
    // Per logon session: two users on one PC each get their own tray app.
    private const string InstanceMutexName = @"Local\otak-kvm.app";
    private const string ShowSignalName = @"Local\otak-kvm.app.show";

    private TrayHost? _tray;
    private MainWindow? _mainWindow;
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showSignal;
    private RegisteredWaitHandle? _showWait;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Velopack bootstrap MUST run before any UI. On a plain
        // `dotnet run` (not packed) it is a no-op that swallows its own
        // exception — see OtakKvmUpdaterService.AppBootstrap.
        OtakKvmUpdaterService.AppBootstrap();

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                AppErrorLog.Write("unhandled (non-UI thread)", ex);
            }
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppErrorLog.Write("unobserved task", args.Exception);
            args.SetObserved();
        };

        // A second launch (e.g. the shortcut clicked again while the app
        // sits in the tray) brings the running instance's window forward
        // instead of adding a second tray icon.
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            _showSignal.Set();
            Shutdown();
            return;
        }

        _showWait = ThreadPool.RegisterWaitForSingleObject(
            _showSignal,
            (_, _) => Dispatcher.BeginInvoke(ShowMainWindow),
            state: null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        _mainWindow = new MainWindow();
        _tray = new TrayHost(this, _mainWindow);

        // Nothing starts this app automatically, so a launch is always the
        // user asking for it: show the window rather than only a tray icon
        // they may not notice.
        ShowMainWindow();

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
        _showWait?.Unregister(null);
        _showSignal?.Dispose();
        if (_instanceMutex is not null)
        {
            if (_tray is not null)
            {
                // Only the first instance owns the mutex.
                _instanceMutex.ReleaseMutex();
            }

            _instanceMutex.Dispose();
        }

        base.OnExit(e);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Known IPC failures get their own sentence; FriendlyError logs any
        // other exception itself, so log here only when it did not.
        var text = FriendlyError.Describe(e.Exception);
        if (text != FriendlyError.Unexpected)
        {
            AppErrorLog.Write("unhandled (UI thread)", e.Exception);
        }

        MessageBox.Show(
            text + Environment.NewLine + Environment.NewLine + "otak-kvm はこのまま動作を続けます。",
            "otak-kvm",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
