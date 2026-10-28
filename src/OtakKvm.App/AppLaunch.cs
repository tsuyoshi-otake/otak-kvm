using System.Diagnostics;
using System.IO;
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
/// Start menu shows the settings window as before. A tray that finds a newer
/// build installed starts it with <see cref="ReplacesRunningArgument"/> and
/// exits (#50).
/// </summary>
internal static class AppLaunch
{
    /// <summary>The argument the Run key and the restart registration pass.</summary>
    public const string AutostartArgument = "--autostart";

    /// <summary>
    /// Passed by a tray that replaces itself with a newly installed build
    /// (#50): the instance being replaced is still exiting, so the new one
    /// waits for the single-instance mutex instead of giving up at once.
    /// </summary>
    public const string ReplacesRunningArgument = "--replaces-running";

    /// <summary>
    /// How long a <see cref="ReplacesRunningArgument"/> start waits for the
    /// instance it replaces to release the mutex. Exiting takes well under a
    /// second; a replaced instance that hangs longer keeps the tray, and the
    /// new one exits (tray only) or asks it to show its window.
    /// </summary>
    public static readonly TimeSpan HandOffWait = TimeSpan.FromSeconds(15);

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
    /// How long this launch waits for the single-instance mutex: only a
    /// hand-off from the instance it replaces waits; any other start decides
    /// at once, as before.
    /// </summary>
    public static TimeSpan InstanceWait(IReadOnlyList<string> args) =>
        args.Any(a => string.Equals(a, ReplacesRunningArgument, StringComparison.OrdinalIgnoreCase))
            ? HandOffWait
            : TimeSpan.Zero;

    /// <summary>
    /// Take the single-instance mutex within <paramref name="wait"/>. True
    /// when this process now owns it. A mutex abandoned by an instance that
    /// died holding it is owned by this process after the wait, so it counts.
    /// </summary>
    public static bool TryAcquireInstance(Mutex mutex, TimeSpan wait)
    {
        try
        {
            return mutex.WaitOne(wait);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    /// <summary>
    /// The arguments for the build that replaces this tray: the hand-off
    /// marker, and <see cref="AutostartArgument"/> unless the settings window
    /// was open, so the new instance looks the way the old one did.
    /// </summary>
    public static IReadOnlyList<string> RelaunchArguments(bool showWindow) =>
        showWindow
            ? [ReplacesRunningArgument]
            : [ReplacesRunningArgument, AutostartArgument];

    /// <summary>
    /// True when <paramref name="processPath"/> is this app's own apphost
    /// (<c>otak-kvm.exe</c>), the only image a relaunch may start: under
    /// <c>dotnet otak-kvm.dll</c> or a test host, starting the process path
    /// again would run something else.
    /// </summary>
    public static bool IsAppHost(string? processPath, string? assemblyName) =>
        !string.IsNullOrEmpty(processPath)
        && !string.IsNullOrEmpty(assemblyName)
        && string.Equals(Path.GetFileName(processPath), assemblyName + ".exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Start the build now on disk to replace this tray (#50). True when it
    /// started; the caller then exits so the new instance gets the mutex.
    /// Never throws: a failure is logged and the caller keeps running.
    /// </summary>
    public static bool TryStartReplacement(bool showWindow)
    {
        var exe = Environment.ProcessPath;
        if (!IsAppHost(exe, typeof(AppLaunch).Assembly.GetName().Name))
        {
            // The file name only: a path could name the user's profile.
            AppErrorLog.Write("relaunch after update", new InvalidOperationException(
                $"Not started from the app's own exe ({Path.GetFileName(exe)}); the new build is not started."));
            return false;
        }

        try
        {
            var start = new ProcessStartInfo(exe!)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe),
            };
            foreach (var argument in RelaunchArguments(showWindow))
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception ex)
        {
            AppErrorLog.Write("relaunch after update", ex);
            return false;
        }
    }

    /// <summary>
    /// Ask Restart Manager to start the app again, tray only, after an
    /// installer closes it to update its files. Restart Manager honours this
    /// only when it runs as the tray's user; an elevated or silent install
    /// neither closes nor restarts the tray (#50), which
    /// <see cref="InstalledVersionWatch"/> covers. Never throws; a failure is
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

    /// <summary>
    /// Ends this process now with <paramref name="exitCode"/>: no ProcessExit
    /// handlers, finalizers or DLL detach run. Only for a tray whose runtime
    /// was uninstalled (#67), whose own shutdown would need files the
    /// uninstall deleted.
    /// </summary>
    public static void TerminateThisProcess(int exitCode) =>
        TerminateProcess(GetCurrentProcess(), unchecked((uint)exitCode));

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string pwzCommandline, uint dwFlags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);
}
