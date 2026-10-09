using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service.SessionAgent;

/// <summary>
/// What the installed Windows Service does. A LocalSystem service runs in
/// session 0, where low-level hooks see no user input and <c>SendInput</c>
/// reaches no user desktop, so the Service itself only supervises: it keeps
/// one copy of this executable running as SYSTEM in the session that owns the
/// physical console (the Mouse Without Borders design), and that agent hosts
/// the router, transports, input engine and the App's control pipe.
/// </summary>
/// <remarks>
/// Every pass of the loop ends in exactly one of three outcomes:
/// <list type="bullet">
/// <item><description>the agent exited on its own (or never started): wait
/// <see cref="AgentRestartPolicy.NextDelay"/>, then start again;</description></item>
/// <item><description>the console moved to another session (user switch,
/// logon after logoff): stop the agent and start one in the new session at
/// once;</description></item>
/// <item><description>the Service is stopping: stop the agent and return.</description></item>
/// </list>
/// Stopping is graceful first (<see cref="IAgentProcess.RequestStop"/>) and
/// forced after <see cref="GracePeriod"/>.
/// </remarks>
public sealed class SessionAgentLauncher : BackgroundService
{
    private readonly ISessionAgentHost _host;
    private readonly ILogger _logger;
    private readonly AgentRestartPolicy _policy;

    public SessionAgentLauncher(ISessionAgentHost host, ILogger<SessionAgentLauncher> logger)
        : this(host, logger, new AgentRestartPolicy())
    {
    }

    public SessionAgentLauncher(ISessionAgentHost host, ILogger logger, AgentRestartPolicy policy)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    }

    /// <summary>How often the console session is re-read while an agent runs.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a stopping agent may take before it is terminated.</summary>
    public TimeSpan GracePeriod { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Agents started so far (diagnostics and tests).</summary>
    public int Launches => Volatile.Read(ref _launches);

    private int _launches;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(KvmLogEvents.SessionAgentLauncher, "Session agent launcher started");
        while (!stoppingToken.IsCancellationRequested)
        {
            var session = _host.ActiveConsoleSessionId();
            if (session is null)
            {
                if (!await DelayAsync(PollInterval, stoppingToken).ConfigureAwait(false))
                {
                    break;
                }

                continue;
            }

            IAgentProcess agent;
            try
            {
                agent = _host.Launch(session.Value);
                Interlocked.Increment(ref _launches);
            }
            catch (Exception ex)
            {
                var retry = _policy.NextDelay(TimeSpan.Zero);
                _logger.LogWarning(
                    KvmLogEvents.SessionAgentLauncher,
                    ex,
                    "Session agent could not be started in session {Session}; retry in {DelayMs} ms (failure {Failures})",
                    session.Value, (int)retry.TotalMilliseconds, _policy.Failures);
                if (!await DelayAsync(retry, stoppingToken).ConfigureAwait(false))
                {
                    break;
                }

                continue;
            }

            _logger.LogInformation(
                KvmLogEvents.SessionAgentLauncher,
                "Session agent started: pid={Pid} session={Session}", agent.ProcessId, session.Value);

            var (outcome, ranFor, exitCode) = await SuperviseAsync(agent, session.Value, stoppingToken).ConfigureAwait(false);
            if (outcome == SupervisionOutcome.Stopping)
            {
                break;
            }

            if (outcome == SupervisionOutcome.SessionChanged)
            {
                _policy.Reset();
                continue;
            }

            var delay = _policy.NextDelay(ranFor);
            _logger.LogWarning(
                KvmLogEvents.SessionAgentLauncher,
                "Session agent exited: code={ExitCode} ranForMs={RanForMs}; restart in {DelayMs} ms (failure {Failures})",
                exitCode, (long)ranFor.TotalMilliseconds, (int)delay.TotalMilliseconds, _policy.Failures);
            if (!await DelayAsync(delay, stoppingToken).ConfigureAwait(false))
            {
                break;
            }
        }

        _logger.LogInformation(KvmLogEvents.SessionAgentLauncher, "Session agent launcher stopped");
    }

    private async Task<(SupervisionOutcome Outcome, TimeSpan RanFor, int ExitCode)> SuperviseAsync(
        IAgentProcess agent, uint session, CancellationToken stoppingToken)
    {
        using var owned = agent;
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await Task.WhenAny(agent.Exited, DelayAsync(PollInterval, stoppingToken)).ConfigureAwait(false);
            if (agent.Exited.IsCompleted)
            {
                return (SupervisionOutcome.Exited, started.Elapsed, await agent.Exited.ConfigureAwait(false));
            }

            if (stoppingToken.IsCancellationRequested)
            {
                var code = await StopAgentAsync(agent, "service stopping").ConfigureAwait(false);
                return (SupervisionOutcome.Stopping, started.Elapsed, code);
            }

            var current = _host.ActiveConsoleSessionId();
            if (current is { } moved && moved != session)
            {
                _logger.LogInformation(
                    KvmLogEvents.SessionAgentLauncher,
                    "Console session changed {From} -> {To}; moving the session agent", session, moved);
                var code = await StopAgentAsync(agent, "console session changed").ConfigureAwait(false);
                return (SupervisionOutcome.SessionChanged, started.Elapsed, code);
            }
        }
    }

    /// <returns>The exit code, or -1 when even termination could not be confirmed.</returns>
    private async Task<int> StopAgentAsync(IAgentProcess agent, string reason)
    {
        try
        {
            agent.RequestStop();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(KvmLogEvents.SessionAgentLauncher, ex, "Graceful stop request to agent pid={Pid} failed", agent.ProcessId);
        }

        if (await WaitExitAsync(agent, GracePeriod).ConfigureAwait(false) is { } graceful)
        {
            _logger.LogInformation(
                KvmLogEvents.SessionAgentLauncher,
                "Session agent pid={Pid} stopped ({Reason}): code={ExitCode}", agent.ProcessId, reason, graceful);
            return graceful;
        }

        _logger.LogWarning(
            KvmLogEvents.SessionAgentLauncher,
            "Session agent pid={Pid} did not stop within {GraceMs} ms ({Reason}); terminating",
            agent.ProcessId, (int)GracePeriod.TotalMilliseconds, reason);
        try
        {
            agent.Kill();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(KvmLogEvents.SessionAgentLauncher, ex, "Terminating agent pid={Pid} failed", agent.ProcessId);
        }

        if (await WaitExitAsync(agent, GracePeriod).ConfigureAwait(false) is { } killed)
        {
            return killed;
        }

        _logger.LogError(
            KvmLogEvents.SessionAgentLauncher,
            "Session agent pid={Pid} is still running after termination; it stops itself when this launcher exits",
            agent.ProcessId);
        return -1;
    }

    private static async Task<int?> WaitExitAsync(IAgentProcess agent, TimeSpan timeout)
    {
        var finished = await Task.WhenAny(agent.Exited, Task.Delay(timeout)).ConfigureAwait(false);
        return finished == agent.Exited ? await agent.Exited.ConfigureAwait(false) : null;
    }

    /// <returns>false when cancelled.</returns>
    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private enum SupervisionOutcome
    {
        Exited,
        SessionChanged,
        Stopping,
    }
}
