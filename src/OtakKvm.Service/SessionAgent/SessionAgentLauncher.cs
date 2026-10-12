using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Ipc;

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
/// Every pass of the loop ends in exactly one of four outcomes:
/// <list type="bullet">
/// <item><description>the agent exited on its own (or never started): wait
/// <see cref="AgentRestartPolicy.NextDelay"/>, then start again;</description></item>
/// <item><description>the agent missed <see cref="LivenessMisses"/> liveness
/// checks in a row (<see cref="Probe"/>, #15): stop it, then restart it like
/// an exited one;</description></item>
/// <item><description>the console moved to another session (user switch,
/// logon after logoff): stop the agent and start one in the new session at
/// once;</description></item>
/// <item><description>the Service is stopping: stop the agent and return.</description></item>
/// </list>
/// Stopping is graceful first (<see cref="IAgentProcess.RequestStop"/>) and
/// forced after <see cref="GracePeriod"/>. Every change of what the launcher
/// is doing is published as a <see cref="LauncherStatus"/>
/// (<see cref="StatusChanged"/>), so the App can tell a restarting agent
/// from a stopped Service while the agent's pipe does not answer.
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

    /// <summary>
    /// Asks the running agent whether it is alive (the
    /// <see cref="OtakKvmIpcConstants.GetAgentHealthMethod"/> call over its
    /// pipe). Null turns the liveness check off. A probe that throws, does not
    /// answer within <see cref="LivenessTimeout"/>, answers for another
    /// process or reports a stuck hook thread counts as a miss.
    /// </summary>
    public Func<CancellationToken, Task<AgentHealthSnapshot?>>? Probe { get; init; }

    /// <summary>How often the agent is probed; the first probe waits this long after the start too.</summary>
    public TimeSpan LivenessInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long one probe may take.</summary>
    public TimeSpan LivenessTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Consecutive misses after which the agent is stopped and started again.</summary>
    public int LivenessMisses { get; init; } = 3;

    /// <summary>
    /// Receives every new <see cref="LauncherStatus"/> (the Service writes it
    /// to <see cref="LauncherStatusFile.DefaultPath"/>). Called on the
    /// launcher's loop; an exception is logged once per run of failures and
    /// never stops the launcher.
    /// </summary>
    public Action<LauncherStatus>? StatusChanged { get; init; }

    /// <summary>Agents started so far (diagnostics and tests).</summary>
    internal int Launches => Volatile.Read(ref _launches);

    /// <summary>The last published status.</summary>
    public LauncherStatus Status => Volatile.Read(ref _status);

    private int _launches;
    private LauncherStatus _status = new(nameof(LauncherPhase.Starting), DateTimeOffset.UtcNow);
    private bool _publishFailing;
    private AgentEndReason? _lastEnd;
    private int? _lastExitCode;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(KvmLogEvents.SessionAgentLauncher, "Session agent launcher started");
        Publish(LauncherPhase.Starting, force: true);
        while (!stoppingToken.IsCancellationRequested)
        {
            var session = _host.ActiveConsoleSessionId();
            if (session is null)
            {
                Publish(LauncherPhase.WaitingForSession);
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
                _lastEnd = AgentEndReason.LaunchFailed;
                _lastExitCode = null;
                Publish(LauncherPhase.RestartPending, session, nextRestartAt: DateTimeOffset.UtcNow + retry);
                if (!await DelayAsync(retry, stoppingToken).ConfigureAwait(false))
                {
                    break;
                }

                continue;
            }

            _logger.LogInformation(
                KvmLogEvents.SessionAgentLauncher,
                "Session agent started: pid={Pid} session={Session}", agent.ProcessId, session.Value);
            Publish(LauncherPhase.Running, session, agent.ProcessId, DateTimeOffset.UtcNow);

            var (outcome, ranFor, exitCode) = await SuperviseAsync(agent, session.Value, stoppingToken).ConfigureAwait(false);
            if (outcome == SupervisionOutcome.Stopping)
            {
                break;
            }

            _lastExitCode = exitCode;
            if (outcome == SupervisionOutcome.SessionChanged)
            {
                _lastEnd = AgentEndReason.SessionChanged;
                _policy.Reset();
                continue;
            }

            var delay = _policy.NextDelay(ranFor);
            if (outcome == SupervisionOutcome.Unresponsive)
            {
                _lastEnd = AgentEndReason.Unresponsive;
                _logger.LogWarning(
                    KvmLogEvents.SessionAgentLauncher,
                    "Session agent stopped after {MaxMisses} missed liveness checks: code={ExitCode} ranForMs={RanForMs}; restart in {DelayMs} ms (failure {Failures})",
                    LivenessMisses, exitCode, (long)ranFor.TotalMilliseconds, (int)delay.TotalMilliseconds, _policy.Failures);
            }
            else
            {
                _lastEnd = AgentEndReason.Exited;
                _logger.LogWarning(
                    KvmLogEvents.SessionAgentLauncher,
                    "Session agent exited: code={ExitCode} ranForMs={RanForMs}; restart in {DelayMs} ms (failure {Failures})",
                    exitCode, (long)ranFor.TotalMilliseconds, (int)delay.TotalMilliseconds, _policy.Failures);
            }

            Publish(LauncherPhase.RestartPending, session, nextRestartAt: DateTimeOffset.UtcNow + delay);
            if (!await DelayAsync(delay, stoppingToken).ConfigureAwait(false))
            {
                break;
            }
        }

        Publish(LauncherPhase.Stopped);
        _logger.LogInformation(KvmLogEvents.SessionAgentLauncher, "Session agent launcher stopped");
    }

    private async Task<(SupervisionOutcome Outcome, TimeSpan RanFor, int ExitCode)> SuperviseAsync(
        IAgentProcess agent, uint session, CancellationToken stoppingToken)
    {
        using var owned = agent;
        var started = System.Diagnostics.Stopwatch.StartNew();

        // The probe runs beside the loop, so an exit, a session change or a
        // stop is still seen within PollInterval while it waits.
        Task<string?>? probe = null;
        var nextProbeAt = LivenessInterval;
        var misses = 0;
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

            if (Probe is not { } check)
            {
                continue;
            }

            if (probe is { IsCompleted: true })
            {
                var miss = await probe.ConfigureAwait(false);
                probe = null;
                if (miss is null)
                {
                    if (misses > 0)
                    {
                        _logger.LogInformation(
                            KvmLogEvents.SessionAgentLauncher,
                            "Session agent pid={Pid} answered the liveness check again after {Misses} misses",
                            agent.ProcessId, misses);
                    }

                    misses = 0;
                }
                else
                {
                    misses++;
                    _logger.LogWarning(
                        KvmLogEvents.SessionAgentLauncher,
                        "Session agent pid={Pid} did not answer the liveness check ({Reason}); miss {Misses} of {MaxMisses}",
                        agent.ProcessId, miss, misses, LivenessMisses);
                    if (misses >= LivenessMisses)
                    {
                        var code = await StopAgentAsync(agent, "unresponsive").ConfigureAwait(false);
                        return (SupervisionOutcome.Unresponsive, started.Elapsed, code);
                    }
                }
            }

            if (probe is null && started.Elapsed >= nextProbeAt)
            {
                probe = CheckLivenessAsync(check, agent.ProcessId, stoppingToken);
                nextProbeAt = started.Elapsed + LivenessInterval;
            }
        }
    }

    /// <returns>Why the agent counts as not alive; null when it answered as itself with a working hook thread. Never throws.</returns>
    private async Task<string?> CheckLivenessAsync(
        Func<CancellationToken, Task<AgentHealthSnapshot?>> probe, int processId, CancellationToken stoppingToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(LivenessTimeout);
        try
        {
            var health = await probe(deadline.Token).WaitAsync(LivenessTimeout, stoppingToken).ConfigureAwait(false);
            return health switch
            {
                null => "empty answer",
                { ProcessId: var pid } when pid != processId => $"answered by pid {pid}",
                { HooksResponsive: false } => "input hook thread not responding",
                _ => null,
            };
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && deadline.IsCancellationRequested))
        {
            // WaitAsync can give up just before the deadline's own timer
            // fires; disposing the source then would leave the abandoned
            // probe's token uncancelled and its pipe connect running.
            deadline.Cancel();
            return $"no answer within {(int)LivenessTimeout.TotalMilliseconds} ms";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    // Publishes only a real change (UpdatedAt aside), so polling for a
    // console session does not rewrite the status every second.
    private void Publish(
        LauncherPhase phase,
        uint? session = null,
        int? processId = null,
        DateTimeOffset? startedAt = null,
        DateTimeOffset? nextRestartAt = null,
        bool force = false)
    {
        var previous = Status;
        var status = new LauncherStatus(
            phase.ToString(),
            DateTimeOffset.UtcNow,
            session,
            processId,
            startedAt,
            _lastEnd?.ToString(),
            _lastExitCode,
            nextRestartAt,
            _policy.Failures);
        if (!force && status with { UpdatedAt = previous.UpdatedAt } == previous)
        {
            return;
        }

        Volatile.Write(ref _status, status);
        if (StatusChanged is not { } sink)
        {
            return;
        }

        try
        {
            sink(status);
            if (_publishFailing)
            {
                _publishFailing = false;
                _logger.LogInformation(KvmLogEvents.SessionAgentLauncher, "Launcher status is published again");
            }
        }
        catch (Exception ex)
        {
            if (!_publishFailing)
            {
                _publishFailing = true;
                _logger.LogWarning(
                    KvmLogEvents.SessionAgentLauncher,
                    ex,
                    "Launcher status could not be published; the tray cannot tell a restarting agent from a stopped service until it is");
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
        Unresponsive,
        SessionChanged,
        Stopping,
    }
}
