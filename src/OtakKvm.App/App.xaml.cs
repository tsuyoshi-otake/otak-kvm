using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using H.NotifyIcon;
using OtakKvm.App.Updates;
using OtakKvm.App.ViewModels;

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
    private bool _endWithoutRuntimeShutdown;
    private readonly HashSet<Type> _shownFailures = [];

    /// <summary>Shared by the tray and the About page; set before either exists.</summary>
    internal AppUpdater? Updater { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Render in software. This is a mostly idle tray app with a static
        // settings window; hardware rendering loads the GPU's Direct3D
        // driver, which keeps ~70 MB of private memory for the life of the
        // process (measured 132 MB -> 64 MB idle on an NVIDIA box). Mica
        // falls back to a flat dark background, which is the only visible
        // difference.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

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
        // instead of adding a second tray icon. A second automatic start
        // (the Run key while the user already started it) just exits. A
        // build started by the tray it replaces (#50) first waits for that
        // tray to exit and release the mutex.
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        _instanceMutex = new Mutex(initiallyOwned: false, InstanceMutexName);
        var isFirstInstance = AppLaunch.TryAcquireInstance(_instanceMutex, AppLaunch.InstanceWait(e.Args));
        var action = AppLaunch.Decide(e.Args, isFirstInstance);
        if (!isFirstInstance)
        {
            if (action == LaunchAction.ShowRunningInstance)
            {
                _showSignal.Set();
            }

            Shutdown();
            return;
        }

        _showWait = ThreadPool.RegisterWaitForSingleObject(
            _showSignal,
            (_, _) => Dispatcher.BeginInvoke(ShowMainWindow),
            state: null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        Updater = AppUpdater.ForThisApp();
        _tray = new TrayHost(this, Updater);

        // An installer that closes the app through Restart Manager to
        // replace its files brings it back, tray only, once the update is
        // done. When Restart Manager cannot (#50), TrayHost notices the new
        // build and calls RelaunchForUpdate.
        AppLaunch.RegisterForRestartAfterUpdate();

        // Started at sign-in (Run key) or after an update: the tray icon is
        // enough. Started by the user: show the window rather than only a
        // tray icon they may not notice.
        if (action == LaunchAction.ShowWindow)
        {
            ShowMainWindow();
        }
    }

    /// <summary>
    /// Show (creating it if needed) and activate the settings window. The
    /// window lives only while it is open: closing it releases its pages,
    /// view models and visuals, so the app sits in the tray without keeping
    /// the whole UI loaded.
    /// </summary>
    internal MainWindow ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow();
            _mainWindow.Closed += OnMainWindowClosed;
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
        return _mainWindow;
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, _mainWindow))
        {
            _mainWindow = null;
        }

        // The closed window is garbage now. Collect once the dispatcher is
        // idle (after WPF finishes tearing it down) so its memory goes back
        // to the OS instead of waiting for the next allocation-driven GC.
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, static () =>
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true));
    }

    /// <summary>
    /// Replace this process with the build an installer just put on disk
    /// (#50): start it, then exit so it can take the single-instance mutex.
    /// It shows the window only if this one had it open. When the start
    /// fails, this process keeps running (the failure is logged).
    /// </summary>
    internal void RelaunchForUpdate()
    {
        if (AppLaunch.TryStartReplacement(showWindow: _mainWindow is not null))
        {
            ExitApplication();
        }
    }

    /// <summary>
    /// Replace this process with one on the installed .NET runtime after the
    /// runtime it started on was uninstalled (#67), as
    /// <see cref="RelaunchForUpdate"/> does, but end without the runtime's own
    /// shutdown (see <see cref="OnExit"/>).
    /// </summary>
    internal void RelaunchOnInstalledRuntime()
    {
        if (AppLaunch.TryStartReplacement(showWindow: _mainWindow is not null))
        {
            _endWithoutRuntimeShutdown = true;
            ExitApplication();
        }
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
        Updater?.Dispose();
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

        if (_endWithoutRuntimeShutdown)
        {
            // The runtime's shutdown runs the module uninitializer of WPF's
            // C++/CLI assemblies, which loads vcruntime140_cor3.dll from the
            // uninstalled runtime: an unhandled DllNotFoundException ends
            // the process with 0xe0434352 and a crash report, after the
            // replacement already started. The icon, the window and the
            // mutex are released above, so nothing is left to clean up.
            AppLaunch.TerminateThisProcess(e.ApplicationExitCode);
        }
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // With the runtime this process started on uninstalled (#67), what
        // failed is most likely an assembly that can no longer load, and a
        // message box would fail the same way inside a window procedure,
        // which ends the process (0xc000041d). The tray starts a new process
        // on the installed runtime instead.
        if (_tray?.RuntimeWasRemoved() == true)
        {
            AppErrorLog.Write("unhandled (UI thread) on a removed .NET runtime; not shown", e.Exception);
            e.Handled = true;
            return;
        }

        AppErrorLog.Write("unhandled (UI thread)", e.Exception);
        e.Handled = true;

        // A toast, not a dialog: the tray keeps running, so there is nothing
        // to answer. Once per kind of failure, because one that comes back
        // with every poll would otherwise show every 5 s; the log has all.
        if (!_shownFailures.Add(e.Exception.GetType()))
        {
            return;
        }

        var text = FriendlyError.DescribeUnhandled(e.Exception);
        if (_tray is not null)
        {
            _tray.ShowNotification(TrayHost.NotificationCategory.Error, "otak-kvm", text);
            return;
        }

        // The tray icon itself could not be created: nothing else can tell
        // the user why the app does not appear.
        MessageBox.Show(text, "otak-kvm", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
