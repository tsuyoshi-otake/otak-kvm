using Microsoft.Extensions.Hosting;

namespace OtakKvm.Service.SessionAgent;

/// <summary>
/// Lets the Service Control Manager see a launcher failure (#39). When a
/// <see cref="BackgroundService"/> throws, the .NET host only stops the
/// application, and the Windows Service then reports SERVICE_STOPPED with
/// exit code 0: SCM takes that as a clean stop, the MSI's recovery actions
/// (restart after 5 s) never run, and the KVM stays down until the next
/// boot. With this, such a stop ends with ERROR_EXCEPTION_IN_SERVICE, which
/// SCM counts as a failure because the MSI sets the service's non-crash
/// failure flag (<c>sc.exe failureflag otak-kvm 1</c>).
/// </summary>
internal static class LauncherFaultExitCode
{
    /// <summary>ERROR_EXCEPTION_IN_SERVICE.</summary>
    public const int ExceptionInService = 1064;

    /// <summary>
    /// When the application starts stopping, call
    /// <paramref name="setExitCode"/> with <see cref="ExceptionInService"/>
    /// if <paramref name="launcher"/>'s task has already ended without
    /// completing (faulted, or cancelled by something other than the stop,
    /// which only cancels it after this point). A stop SCM asked for finds
    /// the task still running and sets nothing.
    /// </summary>
    public static void Register(IHostApplicationLifetime lifetime, BackgroundService launcher, Action<int> setExitCode)
    {
        lifetime.ApplicationStopping.Register(() =>
        {
            if (launcher.ExecuteTask is { IsCompleted: true, IsCompletedSuccessfully: false })
            {
                setExitCode(ExceptionInService);
            }
        });
    }
}
