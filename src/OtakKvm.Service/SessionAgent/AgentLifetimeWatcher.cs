using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service.SessionAgent;

/// <summary>
/// Runs inside the session agent and stops the host when the launcher asks
/// (its stop event is signalled) or when the launcher process is gone, so an
/// agent never outlives the Service that owns it. If either cannot be opened
/// the agent cannot be supervised and stops at once.
/// </summary>
public sealed class AgentLifetimeWatcher : BackgroundService
{
    private readonly AgentCommandLine _commandLine;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger _logger;

    public AgentLifetimeWatcher(
        AgentCommandLine commandLine,
        IHostApplicationLifetime lifetime,
        ILogger<AgentLifetimeWatcher> logger)
    {
        _commandLine = commandLine ?? throw new ArgumentNullException(nameof(commandLine));
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        EventWaitHandle stopEvent;
        Process parent;
        try
        {
            stopEvent = EventWaitHandle.OpenExisting(_commandLine.StopEventName);
        }
        catch (Exception ex)
        {
            _logger.LogError(KvmLogEvents.SessionAgentLifetime, ex, "Session agent cannot open its stop event; stopping");
            _lifetime.StopApplication();
            return;
        }

        using (stopEvent)
        {
            try
            {
                parent = Process.GetProcessById(_commandLine.ParentProcessId);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    KvmLogEvents.SessionAgentLifetime, ex,
                    "Session agent cannot find launcher pid={ParentPid}; stopping", _commandLine.ParentProcessId);
                _lifetime.StopApplication();
                return;
            }

            using (parent)
            {
                _logger.LogInformation(
                    KvmLogEvents.SessionAgentLifetime,
                    "Session agent running under launcher pid={ParentPid} in session {Session}",
                    _commandLine.ParentProcessId, Process.GetCurrentProcess().SessionId);

                var stopRequested = WaitAsync(stopEvent, stoppingToken);
                var launcherExited = parent.WaitForExitAsync(stoppingToken);
                var first = await Task.WhenAny(stopRequested, launcherExited).ConfigureAwait(false);
                if (stoppingToken.IsCancellationRequested)
                {
                    return; // The host is already stopping for another reason.
                }

                var reason = first == stopRequested ? "StopRequested" : "LauncherExited";
                _logger.LogInformation(
                    KvmLogEvents.SessionAgentLifetime,
                    "Session agent stopping: Reason={Reason} ParentPid={ParentPid}", reason, _commandLine.ParentProcessId);
                _lifetime.StopApplication();
            }
        }
    }

    // Completes when the handle is signalled or the token is cancelled; never throws.
    private static Task WaitAsync(WaitHandle handle, CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(
            handle, (_, _) => done.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
        var cancel = ct.Register(() => done.TrySetResult());
        _ = done.Task.ContinueWith(
            _ =>
            {
                registration.Unregister(null);
                cancel.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return done.Task;
    }
}
