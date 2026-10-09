using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Service.SessionAgent;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The installed Service's supervision of its session agent: start one in
/// the console session, restart it with backoff when it dies, move it when
/// the console session changes, and stop it (gracefully, then by force) when
/// the Service stops.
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

    private static SessionAgentLauncher NewLauncher(FakeHost host) => new(
        host,
        NullLogger.Instance,
        new AgentRestartPolicy { BaseDelay = TimeSpan.FromMilliseconds(5), MaxDelay = TimeSpan.FromMilliseconds(20) })
    {
        PollInterval = TimeSpan.FromMilliseconds(10),
        GracePeriod = TimeSpan.FromMilliseconds(100),
    };

    private sealed class FakeHost : ISessionAgentHost
    {
        private readonly ConcurrentQueue<FakeAgent> _launched = new();
        private readonly SemaphoreSlim _launchedSignal = new(0);
        private int _attempts;
        private volatile object? _session;

        public uint? Session
        {
            get => (uint?)_session;
            set => _session = value;
        }

        public bool AgentsIgnoreStop { get; init; }

        public int FailuresBeforeSuccess { get; init; }

        public int LaunchAttempts => Volatile.Read(ref _attempts);

        public uint? ActiveConsoleSessionId() => Session;

        public IAgentProcess Launch(uint sessionId)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            if (attempt <= FailuresBeforeSuccess)
            {
                throw new System.ComponentModel.Win32Exception(5, "fake launch failure");
            }

            var agent = new FakeAgent(sessionId, attempt, AgentsIgnoreStop);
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
