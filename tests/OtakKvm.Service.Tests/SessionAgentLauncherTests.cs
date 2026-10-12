using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Ipc;
using OtakKvm.Service.SessionAgent;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The installed Service's supervision of its session agent: start one in
/// the console session, restart it with backoff when it dies, move it when
/// the console session changes, stop it (gracefully, then by force) when
/// the Service stops, restart it when it stops answering the liveness check,
/// and publish what it is doing (#15).
/// </summary>
public sealed class SessionAgentLauncherTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task StartsTheAgentInTheConsoleSession_AndStopsItGracefullyWithTheService()
    {
        var host = new FakeHost { Session = 1 };
        var launcher = NewLauncher(host);

        await launcher.StartAsync(CancellationToken.None);
        var agent = await host.NextLaunchAsync();
        agent.SessionId.ShouldBe(1u);

        await launcher.StopAsync(CancellationToken.None);

        agent.StopRequested.ShouldBeTrue();
        agent.Killed.ShouldBeFalse();
        agent.Disposed.ShouldBeTrue();
        launcher.Launches.ShouldBe(1);
    }

    [Fact]
    public async Task WaitsWhileNoSessionOwnsTheConsole()
    {
        var host = new FakeHost { Session = null };
        var launcher = NewLauncher(host);

        await launcher.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        launcher.Launches.ShouldBe(0);

        host.Session = 2;
        (await host.NextLaunchAsync()).SessionId.ShouldBe(2u);
        await launcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RestartsAnAgentThatExitsOnItsOwn()
    {
        var host = new FakeHost { Session = 1 };
        var launcher = NewLauncher(host);

        await launcher.StartAsync(CancellationToken.None);
        var first = await host.NextLaunchAsync();
        first.Exit(3);

        var second = await host.NextLaunchAsync();
        second.SessionId.ShouldBe(1u);
        first.Disposed.ShouldBeTrue();
        first.StopRequested.ShouldBeFalse();
        await launcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task MovesTheAgentWhenTheConsoleSessionChanges()
    {
        var host = new FakeHost { Session = 1 };
        var launcher = NewLauncher(host);

        await launcher.StartAsync(CancellationToken.None);
        var first = await host.NextLaunchAsync();

        host.Session = 4;
        var second = await host.NextLaunchAsync();

        first.StopRequested.ShouldBeTrue();
        first.Disposed.ShouldBeTrue();
        second.SessionId.ShouldBe(4u);
        await launcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task KeepsTheAgentWhileTheConsoleBrieflyHasNoSession()
    {
        var host = new FakeHost { Session = 1 };
        var launcher = NewLauncher(host);

        await launcher.StartAsync(CancellationToken.None);
        var agent = await host.NextLaunchAsync();
        host.Session = null;
        await Task.Delay(100);
        host.Session = 1;
        await Task.Delay(50);

        agent.StopRequested.ShouldBeFalse();
        launcher.Launches.ShouldBe(1);
        await launcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TerminatesAnAgentThatIgnoresTheStopRequest()
    {
        var host = new FakeHost { Session = 1, AgentsIgnoreStop = true };
        var launcher = NewLauncher(host);

        await launcher.StartAsync(CancellationToken.None);
        var agent = await host.NextLaunchAsync();
        await launcher.StopAsync(CancellationToken.None);

        agent.StopRequested.ShouldBeTrue();
        agent.Killed.ShouldBeTrue();
        agent.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task RetriesALaunchThatFails()
    {
        var host = new FakeHost { Session = 1, FailuresBeforeSuccess = 2 };
        var launcher = NewLauncher(host);

        await launcher.StartAsync(CancellationToken.None);
        var agent = await host.NextLaunchAsync();

        host.LaunchAttempts.ShouldBe(3);
        agent.SessionId.ShouldBe(1u);
        launcher.Launches.ShouldBe(1);
        await launcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StopsWithoutLaunchingWhenCancelledDuringBackoff()
    {
        var host = new FakeHost { Session = 1, FailuresBeforeSuccess = int.MaxValue };
        var launcher = new SessionAgentLauncher(
            host,
            NullLogger.Instance,
            new AgentRestartPolicy { BaseDelay = TimeSpan.FromMinutes(5), MaxDelay = TimeSpan.FromMinutes(5) })
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
        };

        await launcher.StartAsync(CancellationToken.None);
        await host.WaitForAttemptsAsync(1);
        var stop = launcher.StopAsync(CancellationToken.None);

        (await Task.WhenAny(stop, Task.Delay(Wait))).ShouldBe(stop);
        launcher.Launches.ShouldBe(0);
    }

    [Fact]
    public async Task RestartsAnAgentThatStopsAnsweringTheLivenessCheck()
    {
        // A hung pipe: the probe neither answers nor honours cancellation.
        var host = new FakeHost { Session = 1 };
        var probedPids = new ConcurrentQueue<int>();
        var statuses = new ConcurrentQueue<LauncherStatus>();
        var launcher = NewLauncher(
            host,
            _ =>
            {
                probedPids.Enqueue(host.LastPid);
                return new TaskCompletionSource<AgentHealthSnapshot?>().Task;
            },
            statuses.Enqueue);

        await launcher.StartAsync(CancellationToken.None);
        var first = await host.NextLaunchAsync();
        var second = await host.NextLaunchAsync();
        await launcher.StopAsync(CancellationToken.None);

        first.StopRequested.ShouldBeTrue();
        first.Disposed.ShouldBeTrue();
        second.SessionId.ShouldBe(1u);
        probedPids.Count(pid => pid == first.ProcessId).ShouldBe(launcher.LivenessMisses, "stopped on the third miss, not later");
        statuses.ShouldContain(s =>
            s.Phase == nameof(LauncherPhase.RestartPending)
            && s.LastEnd == nameof(AgentEndReason.Unresponsive)
            && s.LastExitCode == 0);
    }

    [Fact]
    public async Task CancelsAProbeThatRunsPastItsDeadline()
    {
        // The real probe honours its token; an abandoned pipe connect must not linger.
        var host = new FakeHost { Session = 1 };
        var tokens = new ConcurrentQueue<CancellationToken>();
        var launcher = NewLauncher(host, async ct =>
        {
            tokens.Enqueue(ct);
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        });

        await launcher.StartAsync(CancellationToken.None);
        var first = await host.NextLaunchAsync();
        await host.NextLaunchAsync();
        await launcher.StopAsync(CancellationToken.None);

        first.StopRequested.ShouldBeTrue();
        tokens.Take(launcher.LivenessMisses).ShouldAllBe(token => token.IsCancellationRequested);
    }

    [Fact]
    public async Task CountsAProbeThatThrowsAsAMiss()
    {
        var host = new FakeHost { Session = 1 };
        var launcher = NewLauncher(host, _ => throw new TimeoutException("fake pipe timeout"));

        await launcher.StartAsync(CancellationToken.None);
        var first = await host.NextLaunchAsync();
        await host.NextLaunchAsync();
        await launcher.StopAsync(CancellationToken.None);

        first.StopRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task KeepsAnAgentThatAnswersTheLivenessCheck()
    {
        var host = new FakeHost { Session = 1 };
        var probes = 0;
        var launcher = NewLauncher(host, _ =>
        {
            Interlocked.Increment(ref probes);
            return Task.FromResult<AgentHealthSnapshot?>(new(host.LastPid, HooksResponsive: true));
        });

        await launcher.StartAsync(CancellationToken.None);
        var agent = await host.NextLaunchAsync();
        await WaitUntilAsync(() => Volatile.Read(ref probes) >= 8, "the agent was not probed");
        await launcher.StopAsync(CancellationToken.None);

        launcher.Launches.ShouldBe(1);
        agent.Killed.ShouldBeFalse();
    }

    [Fact]
    public async Task KeepsAnAgentWithoutInputCapture()
    {
        // HooksResponsive is null while capture is off; that is not a miss.
        var host = new FakeHost { Session = 1 };
        var probes = 0;
        var launcher = NewLauncher(host, _ =>
        {
            Interlocked.Increment(ref probes);
            return Task.FromResult<AgentHealthSnapshot?>(new(host.LastPid, HooksResponsive: null));
        });

        await launcher.StartAsync(CancellationToken.None);
        await host.NextLaunchAsync();
        await WaitUntilAsync(() => Volatile.Read(ref probes) >= 8, "the agent was not probed");
        await launcher.StopAsync(CancellationToken.None);

        launcher.Launches.ShouldBe(1);
    }

    [Fact]
    public async Task RestartsAnAgentWhoseHookThreadIsStuck()
    {
        var host = new FakeHost { Session = 1 };
        var launcher = NewLauncher(host, _ => Task.FromResult<AgentHealthSnapshot?>(new(host.LastPid, HooksResponsive: false)));

        await launcher.StartAsync(CancellationToken.None);
        var first = await host.NextLaunchAsync();
        await host.NextLaunchAsync();
        await launcher.StopAsync(CancellationToken.None);

        first.StopRequested.ShouldBeTrue();
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(null)]
    public async Task CountsAnAnswerFromAnotherProcess_OrNoAnswer_AsAMiss(int? otherPid)
    {
        // An agent left over from an earlier launch may still hold the pipe.
        var host = new FakeHost { Session = 1 };
        var launcher = NewLauncher(host, _ => Task.FromResult<AgentHealthSnapshot?>(
            otherPid is { } pid ? new(host.LastPid + pid, HooksResponsive: true) : null));

        await launcher.StartAsync(CancellationToken.None);
        var first = await host.NextLaunchAsync();
        await host.NextLaunchAsync();
        await launcher.StopAsync(CancellationToken.None);

        first.StopRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task ForgetsMissesOnceTheAgentAnswersAgain()
    {
        // Two misses, one answer, repeated: never three in a row.
        var host = new FakeHost { Session = 1 };
        var probes = 0;
        var launcher = NewLauncher(host, _ =>
            Interlocked.Increment(ref probes) % 3 == 0
                ? Task.FromResult<AgentHealthSnapshot?>(new(host.LastPid, HooksResponsive: true))
                : throw new IOException("fake broken pipe"));

        await launcher.StartAsync(CancellationToken.None);
        var agent = await host.NextLaunchAsync();
        await WaitUntilAsync(() => Volatile.Read(ref probes) >= 12, "the agent was not probed");
        await launcher.StopAsync(CancellationToken.None);

        launcher.Launches.ShouldBe(1);
        agent.Killed.ShouldBeFalse();
    }

    [Fact]
    public async Task NoticesAnExitWhileAProbeIsPending()
    {
        var host = new FakeHost { Session = 1 };
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launcher = new SessionAgentLauncher(
            host,
            NullLogger.Instance,
            new AgentRestartPolicy { BaseDelay = TimeSpan.FromMilliseconds(5), MaxDelay = TimeSpan.FromMilliseconds(20) })
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            GracePeriod = TimeSpan.FromMilliseconds(100),
            LivenessInterval = TimeSpan.FromMilliseconds(20),
            LivenessTimeout = Wait,
            Probe = _ =>
            {
                probeStarted.TrySetResult();
                return new TaskCompletionSource<AgentHealthSnapshot?>().Task;
            },
        };

        await launcher.StartAsync(CancellationToken.None);
        var first = await host.NextLaunchAsync();
        await probeStarted.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        first.Exit(7);

        var second = await host.NextLaunchAsync();
        await launcher.StopAsync(CancellationToken.None);

        first.StopRequested.ShouldBeFalse();
        second.SessionId.ShouldBe(1u);
    }

    [Fact]
    public async Task PublishesWhatItIsDoing()
    {
        var host = new FakeHost { Session = null };
        var statuses = new ConcurrentQueue<LauncherStatus>();
        var launcher = NewLauncher(host, status: statuses.Enqueue);

        await launcher.StartAsync(CancellationToken.None);
        await WaitUntilAsync(
            () => statuses.Any(s => s.Phase == nameof(LauncherPhase.WaitingForSession)),
            "waiting for a session was not published");
        await Task.Delay(100); // ~10 more polls without a session

        host.Session = 3;
        var first = await host.NextLaunchAsync();
        await WaitUntilAsync(() => launcher.Status.Phase == nameof(LauncherPhase.Running), "the running agent was not published");
        var running = launcher.Status;
        running.Session.ShouldBe(3u);
        running.AgentProcessId.ShouldBe(first.ProcessId);
        running.AgentStartedAt.ShouldNotBeNull();

        first.Exit(5);
        var second = await host.NextLaunchAsync();
        await launcher.StopAsync(CancellationToken.None);

        var phases = statuses.Select(s => s.Phase).ToList();
        phases[0].ShouldBe(nameof(LauncherPhase.Starting));
        phases.Count(p => p == nameof(LauncherPhase.WaitingForSession)).ShouldBe(1, "unchanged polls must not republish");
        phases[^1].ShouldBe(nameof(LauncherPhase.Stopped));
        var restart = statuses.Single(s => s.Phase == nameof(LauncherPhase.RestartPending));
        restart.LastEnd.ShouldBe(nameof(AgentEndReason.Exited));
        restart.LastExitCode.ShouldBe(5);
        restart.Session.ShouldBe(3u);
        restart.AgentProcessId.ShouldBeNull();
        restart.Failures.ShouldBe(1);
        restart.NextRestartAt.ShouldNotBeNull();
        restart.NextRestartAt.Value.ShouldBeGreaterThanOrEqualTo(restart.UpdatedAt);
        statuses.Last(s => s.Phase == nameof(LauncherPhase.Running)).AgentProcessId.ShouldBe(second.ProcessId);
        launcher.Status.Phase.ShouldBe(nameof(LauncherPhase.Stopped));
    }

    [Fact]
    public async Task PublishesALaunchFailure()
    {
        var host = new FakeHost { Session = 1, FailuresBeforeSuccess = 1 };
        var statuses = new ConcurrentQueue<LauncherStatus>();
        var launcher = NewLauncher(host, status: statuses.Enqueue);

        await launcher.StartAsync(CancellationToken.None);
        await host.NextLaunchAsync();
        await launcher.StopAsync(CancellationToken.None);

        var restart = statuses.Single(s => s.Phase == nameof(LauncherPhase.RestartPending));
        restart.LastEnd.ShouldBe(nameof(AgentEndReason.LaunchFailed));
        restart.LastExitCode.ShouldBeNull();
        restart.Failures.ShouldBe(1);
    }

    [Fact]
    public async Task ALaunchFailure_DropsThePreviousAgentsExitCode()
    {
        var host = new FakeHost { Session = 1, FailingAttempt = 2 };
        var statuses = new ConcurrentQueue<LauncherStatus>();
        var launcher = NewLauncher(host, status: statuses.Enqueue);

        await launcher.StartAsync(CancellationToken.None);
        (await host.NextLaunchAsync()).Exit(5);
        await host.NextLaunchAsync();
        await launcher.StopAsync(CancellationToken.None);

        var restarts = statuses.Where(s => s.Phase == nameof(LauncherPhase.RestartPending)).ToList();
        restarts.Select(s => (s.LastEnd, s.LastExitCode)).ShouldBe(
        [
            (nameof(AgentEndReason.Exited), 5),
            (nameof(AgentEndReason.LaunchFailed), null),
        ]);
    }

    [Fact]
    public async Task KeepsSupervisingWhenPublishingFails()
    {
        var host = new FakeHost { Session = 1 };
        var attempts = 0;
        var launcher = NewLauncher(host, status: _ =>
        {
            Interlocked.Increment(ref attempts);
            throw new UnauthorizedAccessException("fake status file denied");
        });

        await launcher.StartAsync(CancellationToken.None);
        var first = await host.NextLaunchAsync();
        first.Exit(2);
        await host.NextLaunchAsync();
        await launcher.StopAsync(CancellationToken.None);

        launcher.Launches.ShouldBe(2);
        Volatile.Read(ref attempts).ShouldBeGreaterThanOrEqualTo(4);
        launcher.Status.Phase.ShouldBe(nameof(LauncherPhase.Stopped));
    }


    private static SessionAgentLauncher NewLauncher(
        FakeHost host,
        Func<CancellationToken, Task<AgentHealthSnapshot?>>? probe = null,
        Action<LauncherStatus>? status = null) => new(
        host,
        NullLogger.Instance,
        new AgentRestartPolicy { BaseDelay = TimeSpan.FromMilliseconds(5), MaxDelay = TimeSpan.FromMilliseconds(20) })
    {
        PollInterval = TimeSpan.FromMilliseconds(10),
        GracePeriod = TimeSpan.FromMilliseconds(100),
        Probe = probe,
        LivenessInterval = TimeSpan.FromMilliseconds(20),
        LivenessTimeout = TimeSpan.FromMilliseconds(40),
        LivenessMisses = 3,
        StatusChanged = status,
    };

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, because);
            await Task.Delay(5);
        }
    }

    private sealed class FakeHost : ISessionAgentHost
    {
        private readonly ConcurrentQueue<FakeAgent> _launched = new();
        private readonly SemaphoreSlim _launchedSignal = new(0);
        private int _attempts;
        private int _lastPid;
        private volatile object? _session;

        public uint? Session
        {
            get => (uint?)_session;
            set => _session = value;
        }

        public bool AgentsIgnoreStop { get; init; }

        public int FailuresBeforeSuccess { get; init; }

        /// <summary>The one launch attempt (1-based) that fails, after earlier ones succeeded.</summary>
        public int? FailingAttempt { get; init; }

        public int LaunchAttempts => Volatile.Read(ref _attempts);

        /// <summary>The process id of the agent started last.</summary>
        public int LastPid => Volatile.Read(ref _lastPid);

        public uint? ActiveConsoleSessionId() => Session;

        public IAgentProcess Launch(uint sessionId)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            if (attempt <= FailuresBeforeSuccess || attempt == FailingAttempt)
            {
                throw new System.ComponentModel.Win32Exception(5, "fake launch failure");
            }

            var agent = new FakeAgent(sessionId, attempt, AgentsIgnoreStop);
            Volatile.Write(ref _lastPid, attempt);
            _launched.Enqueue(agent);
            _launchedSignal.Release();
            return agent;
        }

        public async Task<FakeAgent> NextLaunchAsync()
        {
            (await _launchedSignal.WaitAsync(Wait)).ShouldBeTrue("no agent was launched in time");
            _launched.TryDequeue(out var agent).ShouldBeTrue();
            return agent!;
        }

        public async Task WaitForAttemptsAsync(int count)
        {
            var deadline = DateTime.UtcNow + Wait;
            while (LaunchAttempts < count)
            {
                DateTime.UtcNow.ShouldBeLessThan(deadline, "launch was not attempted in time");
                await Task.Delay(5);
            }
        }
    }

    private sealed class FakeAgent(uint sessionId, int pid, bool ignoreStop) : IAgentProcess
    {
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _stopRequested;
        private volatile bool _killed;
        private volatile bool _disposed;

        public uint SessionId { get; } = sessionId;

        public bool StopRequested => _stopRequested;

        public bool Killed => _killed;

        public bool Disposed => _disposed;

        public int ProcessId { get; } = pid;

        public Task<int> Exited => _exited.Task;

        public void Exit(int code) => _exited.TrySetResult(code);

        public void RequestStop()
        {
            _stopRequested = true;
            if (!ignoreStop)
            {
                Exit(0);
            }
        }

        public void Kill()
        {
            _killed = true;
            Exit(1);
        }

        public void Dispose() => _disposed = true;
    }
}
