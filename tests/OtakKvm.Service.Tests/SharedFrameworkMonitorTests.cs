using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Runtime;
using OtakKvm.Service.SessionAgent;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The installed Service restarts itself through SCM recovery once the .NET
/// runtime it runs on was uninstalled and replaced (#67), logs 9011 only when
/// the state changes, and keeps running while nothing can replace it.
/// </summary>
public sealed class SharedFrameworkMonitorTests
{
    private const string Removed = "Microsoft.NETCore.App 10.0.13";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly IReadOnlyList<string> Watched = ["Microsoft.NETCore.App 10.0.13"];

    private readonly DiagnosticLogCapture<SharedFrameworkMonitor> _log = new();
    private readonly FakeLifetime _lifetime = new();
    private readonly List<int> _exitCodes = [];

    [Fact]
    public async Task Replaced_StopsTheServiceWithAnErrorExitCode_AndEndsTheMonitor()
    {
        var checks = new Script(SharedFrameworkState.Installed, SharedFrameworkState.Replaced);
        var monitor = Create(checks);

        await monitor.StartAsync(CancellationToken.None);
        await monitor.ExecuteTask!.WaitAsync(Deadline);

        _exitCodes.ShouldBe([SharedFrameworkMonitor.RuntimeRemovedExitCode]);
        SharedFrameworkMonitor.RuntimeRemovedExitCode.ShouldBe(1157);
        _lifetime.Stops.ShouldBe(1);
        checks.Taken.ShouldBe(2, "nothing is checked after the restart was asked for");
        var restart = _log.WithId(9011).Last();
        restart.Level.ShouldBe(LogLevel.Warning);
        restart.Prop<string>("Outcome").ShouldBe("Restarting");
        restart.Prop<string>("Removed").ShouldBe(Removed);
        restart.Prop<int>("ExitCode").ShouldBe(1157);
    }

    [Fact]
    public async Task Start_LogsTheFrameworksItWatches()
    {
        var monitor = Create(new Script());

        await monitor.StartAsync(CancellationToken.None);
        await WaitUntil(() => _log.WithId(9011).Count > 0);
        await monitor.StopAsync(CancellationToken.None);

        var start = _log.WithId(9011).ShouldHaveSingleItem();
        start.Level.ShouldBe(LogLevel.Information);
        start.Prop<string>("Outcome").ShouldBe("Watching");
        start.Prop<IReadOnlyList<string>>("Frameworks").ShouldBe(Watched);
    }

    [Fact]
    public async Task WhileTheInstallerRuns_ItWaits_AndLogsThatOnce()
    {
        var checks = new Script(
            SharedFrameworkState.RemovalInProgress,
            SharedFrameworkState.RemovalInProgress,
            SharedFrameworkState.RemovalInProgress,
            SharedFrameworkState.Replaced);
        var monitor = Create(checks);

        await monitor.StartAsync(CancellationToken.None);
        await monitor.ExecuteTask!.WaitAsync(Deadline);

        _log.WithId(9011).Select(e => e.Prop<string>("Outcome")).ShouldBe(["Watching", "Waiting", "Restarting"]);
        _lifetime.Stops.ShouldBe(1);
    }

    [Fact]
    public async Task WithoutAReplacement_ItKeepsRunning_UntilOneIsInstalled()
    {
        var stopsBeforeTheReplacement = -1;
        var exitCodesBeforeTheReplacement = -1;
        var checks = new Script(
            SharedFrameworkState.RemovedWithoutReplacement,
            SharedFrameworkState.RemovedWithoutReplacement,
            SharedFrameworkState.RemovedWithoutReplacement,
            SharedFrameworkState.Replaced)
        {
            // Read when the monitor asks for the 4th check, on its own
            // thread: a "not stopped yet" assert from the test thread races
            // the 10 ms interval, after which the 4th check stops it.
            BeforeCheck = index =>
            {
                if (index == 3)
                {
                    stopsBeforeTheReplacement = _lifetime.Stops;
                    exitCodesBeforeTheReplacement = _exitCodes.Count;
                }
            },
        };
        var monitor = Create(checks);

        await monitor.StartAsync(CancellationToken.None);
        await monitor.ExecuteTask!.WaitAsync(Deadline);

        stopsBeforeTheReplacement.ShouldBe(0, "three checks without a replacement stop nothing");
        exitCodesBeforeTheReplacement.ShouldBe(0);
        var outcomes = _log.WithId(9011).Select(e => (e.Prop<string>("Outcome"), e.Level)).ToArray();
        outcomes.ShouldBe([
            ("Watching", LogLevel.Information),
            ("NoReplacement", LogLevel.Warning),
            ("Restarting", LogLevel.Warning),
        ]);
        _lifetime.Stops.ShouldBe(1);
    }

    [Fact]
    public async Task AnUninstallThatRolledBack_IsLoggedAsRestored_AndRestartsNothing()
    {
        var checks = new Script(
            SharedFrameworkState.RemovalInProgress,
            SharedFrameworkState.Installed,
            SharedFrameworkState.Installed);
        var monitor = Create(checks);

        await monitor.StartAsync(CancellationToken.None);
        await WaitUntil(() => checks.Taken >= 3);
        await monitor.StopAsync(CancellationToken.None);

        _log.WithId(9011).Select(e => e.Prop<string>("Outcome")).ShouldBe(["Watching", "Waiting", "Restored"]);
        _lifetime.Stops.ShouldBe(0);
        _exitCodes.ShouldBeEmpty();
        monitor.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task ARealHost_ReportsTheRuntimeExitCode_NotTheLauncherFault()
    {
        // The launcher still runs when the monitor stops the host, so #39's
        // fault code must not replace the one SCM is to see.
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        var launcher = new RunsUntilStopped();
        builder.Services.AddHostedService(_ => launcher);
        builder.Services.AddHostedService(services => new SharedFrameworkMonitor(
            new Script(SharedFrameworkState.Replaced).Next,
            Watched,
            services.GetRequiredService<IHostApplicationLifetime>(),
            _exitCodes.Add,
            _log)
        {
            Interval = TimeSpan.FromMilliseconds(10),
        });
        using var host = builder.Build();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        LauncherFaultExitCode.Register(lifetime, launcher, _exitCodes.Add);
        using var deadline = new CancellationTokenSource(Deadline);

        await host.StartAsync(deadline.Token);
        await host.WaitForShutdownAsync(deadline.Token);

        deadline.IsCancellationRequested.ShouldBeFalse();
        launcher.ExecuteTask!.IsCanceled.ShouldBeTrue();
        _exitCodes.ShouldBe([SharedFrameworkMonitor.RuntimeRemovedExitCode]);
    }

    private SharedFrameworkMonitor Create(Script checks) =>
        new(checks.Next, Watched, _lifetime, _exitCodes.Add, _log)
        {
            Interval = TimeSpan.FromMilliseconds(10),
        };

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        while (!condition())
        {
            await Task.Delay(5, deadline.Token);
        }
    }

    /// <summary>Answers the given states in order, then Installed.</summary>
    private sealed class Script(params SharedFrameworkState[] states)
    {
        private int _taken;

        public int Taken => Volatile.Read(ref _taken);

        /// <summary>Called with the 0-based number of each check before it is answered.</summary>
        public Action<int>? BeforeCheck { get; init; }

        public SharedFrameworkCheck Next()
        {
            var index = Interlocked.Increment(ref _taken) - 1;
            BeforeCheck?.Invoke(index);
            var state = index < states.Length ? states[index] : SharedFrameworkState.Installed;
            return new(state, state == SharedFrameworkState.Installed ? null : Removed);
        }
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private int _stops;

        public int Stops => Volatile.Read(ref _stops);

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => Interlocked.Increment(ref _stops);
    }

    private sealed class RunsUntilStopped : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            Task.Delay(Timeout.Infinite, stoppingToken);
    }
}
