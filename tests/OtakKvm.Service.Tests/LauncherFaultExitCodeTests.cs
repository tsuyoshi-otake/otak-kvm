using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OtakKvm.Service.SessionAgent;

namespace OtakKvm.Service.Tests;

/// <summary>
/// A launcher that fails must stop the Service with an error exit code, or
/// SCM takes the stop as clean and never runs the recovery actions (#39).
/// These run a real .NET host, because the point is the order in which the
/// host stops: a faulted background service makes it call
/// <c>StopApplication</c>, and an outside stop fires ApplicationStopping
/// before it cancels the service.
/// </summary>
public sealed class LauncherFaultExitCodeTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private enum Ending
    {
        /// <summary>Nobody stops the host; the launcher's end must.</summary>
        ByTheLauncher,

        /// <summary>The host is stopped while the launcher runs.</summary>
        StopWhileRunning,

        /// <summary>The host is stopped after the launcher returned.</summary>
        StopAfterReturn,
    }

    [Fact]
    public async Task ALauncherThatThrows_StopsTheHostWithExceptionInService()
    {
        var (codes, launcher) = await RunAsync(_ => throw new InvalidOperationException("launcher bug"), Ending.ByTheLauncher);

        launcher.ExecuteTask!.IsFaulted.ShouldBeTrue();
        codes.ShouldBe([LauncherFaultExitCode.ExceptionInService]);
        LauncherFaultExitCode.ExceptionInService.ShouldBe(1064);
    }

    [Fact]
    public async Task ALauncherCancelledBeforeAnyStop_AlsoCountsAsAFailure()
    {
        var (codes, launcher) = await RunAsync(_ => throw new OperationCanceledException(), Ending.ByTheLauncher);

        launcher.ExecuteTask!.IsCanceled.ShouldBeTrue();
        codes.ShouldBe([LauncherFaultExitCode.ExceptionInService]);
    }

    [Fact]
    public async Task AStopFromOutside_WhileTheLauncherRuns_SetsNothing()
    {
        var (codes, launcher) = await RunAsync(ct => Task.Delay(Timeout.Infinite, ct), Ending.StopWhileRunning);

        launcher.ExecuteTask!.IsCanceled.ShouldBeTrue();
        codes.ShouldBeEmpty();
    }

    [Fact]
    public async Task AStopFromOutside_AfterTheLauncherReturned_SetsNothing()
    {
        var (codes, launcher) = await RunAsync(_ => Task.CompletedTask, Ending.StopAfterReturn);

        launcher.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue();
        codes.ShouldBeEmpty();
    }

    [Fact]
    public void AStop_BeforeTheLauncherStarted_SetsNothing()
    {
        using var host = Build(_ => Task.CompletedTask, out var launcher);
        var codes = new List<int>();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        LauncherFaultExitCode.Register(lifetime, launcher, codes.Add);

        lifetime.StopApplication();

        launcher.ExecuteTask.ShouldBeNull();
        codes.ShouldBeEmpty();
    }

    private static async Task<(List<int> Codes, ScriptedService Launcher)> RunAsync(
        Func<CancellationToken, Task> execute, Ending ending)
    {
        using var host = Build(execute, out var launcher);
        var codes = new List<int>();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        LauncherFaultExitCode.Register(lifetime, launcher, codes.Add);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lifetime.ApplicationStopping.Register(() => stopping.TrySetResult());
        using var deadline = new CancellationTokenSource(Deadline);

        await host.StartAsync(deadline.Token);
        switch (ending)
        {
            case Ending.ByTheLauncher:
                await stopping.Task.WaitAsync(deadline.Token);
                break;
            case Ending.StopAfterReturn:
                await launcher.ExecuteTask!.WaitAsync(deadline.Token);
                break;
        }

        await host.StopAsync(deadline.Token);

        stopping.Task.IsCompleted.ShouldBeTrue();
        deadline.IsCancellationRequested.ShouldBeFalse();
        return (codes, launcher);
    }

    private static IHost Build(Func<CancellationToken, Task> execute, out ScriptedService launcher)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        var service = new ScriptedService(execute);
        builder.Services.AddHostedService(_ => service);
        launcher = service;
        return builder.Build();
    }

    private sealed class ScriptedService(Func<CancellationToken, Task> execute) : BackgroundService
    {
        // async, so an OperationCanceledException leaves the task Canceled
        // and any other exception leaves it Faulted, as for the launcher.
        protected override async Task ExecuteAsync(CancellationToken stoppingToken) =>
            await execute(stoppingToken);
    }
}
