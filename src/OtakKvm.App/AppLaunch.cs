using System.Runtime.InteropServices;

namespace OtakKvm.App;

/// <summary>What one launch of the tray app does.</summary>
internal enum LaunchAction
{
    /// <summary>First instance started by the user: tray icon and the settings window.</summary>
    ShowWindow,

    /// <summary>First instance started at sign-in or after an update: tray icon only.</summary>
    TrayOnly,

    /// <summary>The user launched it again: bring the running instance's window forward and exit.</summary>
    ShowRunningInstance,

    /// <summary>An automatic start found an instance already running: exit without a window.</summary>
    Exit,
}

/// <summary>
/// How the tray app was started (#39). The MSI registers
/// <c>otak-kvm.exe --autostart</c> under HKLM's Run key, and the app
/// registers the same command line with Restart Manager, so a start at
/// sign-in or after an update puts only the tray icon up; a launch from the
/// Start menu shows the settings window as before.
/// </summary>
internal static class AppLaunch
{
    /// <summary>The argument the Run key and the restart registration pass.</summary>
    public const string AutostartArgument = "--autostart";

    // RESTART_NO_CRASH | RESTART_NO_HANG | RESTART_NO_REBOOT: restart only
    // when an installer closed the app to replace its files.
    private const uint RestartAfterUpdateOnly = 1 | 2 | 8;

    /// <summary>
    /// Decide what this launch does. <paramref name="args"/> are the
    /// command-line arguments; unknown ones are ignored.
    /// </summary>
    public static LaunchAction Decide(IReadOnlyList<string> args, bool isFirstInstance)
    {
        var autostart = args.Any(a => string.Equals(a, AutostartArgument, StringComparison.OrdinalIgnoreCase));
        return (isFirstInstance, autostart) switch
        {
            (true, false) => LaunchAction.ShowWindow,
            (true, true) => LaunchAction.TrayOnly,
            (false, false) => LaunchAction.ShowRunningInstance,
            (false, true) => LaunchAction.Exit,
        };
    }

    /// <summary>
    /// Ask Restart Manager to start the app again, tray only, after an
    /// installer closes it to update its files. Never throws; a failure is
    /// logged and the app keeps running without the registration.
    /// </summary>
    public static void RegisterForRestartAfterUpdate()
    {
        var hr = RegisterApplicationRestart(AutostartArgument, RestartAfterUpdateOnly);
        if (hr != 0)
        {
            AppErrorLog.Write("RegisterApplicationRestart", Marshal.GetExceptionForHR(hr) ?? new COMException(null, hr));
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string pwzCommandline, uint dwFlags);
}
