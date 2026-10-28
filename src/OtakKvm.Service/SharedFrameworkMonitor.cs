using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Core.Runtime;

namespace OtakKvm.Service;

/// <summary>
/// Restarts the installed Service when Microsoft Update uninstalls the .NET
/// runtime it runs on (#67). The launcher and its session agent started on
/// that runtime keep only the assemblies they had already loaded, so the
/// next code path that needs another one fails. Once another release is
/// installed and no installer runs any more, this stops the Service with
/// <see cref="RuntimeRemovedExitCode"/>: SCM takes a non-zero exit code as a
/// failure (the MSI sets the non-crash failure flag, #39) and its recovery
/// action starts the Service again after 5 s, and with it a new agent, both
/// on the installed runtime. While nothing can replace the runtime the
/// Service keeps running, since a new process would not start.
/// </summary>
/// <remarks>
/// Every check ends in one outcome: nothing changed (wait for the next
/// check), a new state that does not need a restart (logged once, then
/// wait), or a restart (logged, exit code set, stop requested, monitor
/// done). Logs only state changes, never every check.
/// </remarks>
internal sealed class SharedFrameworkMonitor : BackgroundService
{
    /// <summary>
    /// ERROR_DLL_NOT_FOUND ("One of the library files needed to run this
    /// application cannot be found"), what SCM then logs as the reason
    /// (System event 7024).
    /// </summary>
    public const int RuntimeRemovedExitCode = 1157;

    private readonly Func<SharedFrameworkCheck> _check;
    private readonly IReadOnlyList<string> _watched;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly Action<int> _setExitCode;
    private readonly ILogger _logger;

    /// <param name="check">Reads the state of this process's runtime (<see cref="SharedFrameworkWatch.Check"/>).</param>
    /// <param name="watched">The frameworks watched, logged at start (<see cref="SharedFrameworkWatch.Watched"/>).</param>
    /// <param name="lifetime">Stopped for the restart.</param>
    /// <param name="setExitCode">Sets the exit code the Windows Service reports to SCM.</param>
    /// <param name="logger">Writes 9011.</param>
    public SharedFrameworkMonitor(
        Func<SharedFrameworkCheck> check,
        IReadOnlyList<string> watched,
        IHostApplicationLifetime lifetime,
        Action<int> setExitCode,
        ILogger logger)
    {
        _check = check ?? throw new ArgumentNullException(nameof(check));
        _watched = watched ?? throw new ArgumentNullException(nameof(watched));
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _setExitCode = setExitCode ?? throw new ArgumentNullException(nameof(setExitCode));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>How often the runtime is looked at; the first look waits this long too.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            KvmLogEvents.SharedFramework,
            "Runtime watched for removal: {Outcome} {Frameworks}",
            "Watching", _watched);

        var reported = SharedFrameworkState.Installed;
        while (true)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var check = _check();
            if (check.State == reported)
            {
                continue;
            }

            reported = check.State;
            switch (check.State)
            {
                case SharedFrameworkState.Replaced:
                    _logger.LogWarning(
                        KvmLogEvents.SharedFramework,
                        "Runtime {Removed} was uninstalled: {Outcome}; the Service stops with {ExitCode} so SCM starts it on the installed runtime",
                        check.Removed, "Restarting", RuntimeRemovedExitCode);
                    _setExitCode(RuntimeRemovedExitCode);
                    _lifetime.StopApplication();
                    return;

                case SharedFrameworkState.RemovedWithoutReplacement:
                    _logger.LogWarning(
                        KvmLogEvents.SharedFramework,
                        "Runtime {Removed} was uninstalled: {Outcome}; no release of its major version is installed, so the Service keeps running",
                        check.Removed, "NoReplacement");
                    break;

                case SharedFrameworkState.RemovalInProgress:
                    _logger.LogInformation(
                        KvmLogEvents.SharedFramework,
                        "Runtime {Removed} is being uninstalled: {Outcome} until the installer finishes",
                        check.Removed, "Waiting");
                    break;

                default:
                    _logger.LogInformation(
                        KvmLogEvents.SharedFramework,
                        "Runtime watched for removal: {Outcome} {Frameworks}",
                        "Restored", _watched);
                    break;
            }
        }
    }
}
