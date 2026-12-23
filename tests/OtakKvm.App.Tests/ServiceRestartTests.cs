using OtakKvm.App.ViewModels;

namespace OtakKvm.App.Tests;

public class ServiceRestartTests
{
    [Fact]
    public async Task RestartAndWait_ServiceKeepsAnswering_IsNotReportedAsRestarted()
    {
        // The old process answering a ping right after the request must not
        // count as "back": success needs a down phase first.
        await using var service = new FakeStatusService();
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);

        var result = await ServiceRestart.RestartAndWaitAsync(
            stopWait: TimeSpan.FromSeconds(1), comeBackWait: TimeSpan.FromSeconds(1));

        service.RestartCalls.ShouldBe(1);
        result.Outcome.ShouldBe(RestartOutcome.DidNotStop);
        ServiceRestart.Describe(result).ShouldContain("停止しませんでした");
    }

    // The installed agent is back in 1.6 to 2.1 s, within one probe's wait
    // for the pipe, so no probe ever finds the Service down.
    [Fact]
    public async Task RestartAndWait_ServiceBackBeforeAProbeCouldMissIt_IsReportedAsRestarted()
    {
        var started = DateTimeOffset.UtcNow;
        await using var service = new FakeStatusService(
            FakeStatusService.Snapshot() with { AgentStartedAt = started, AgentProcessId = 100 });
        service.OnRestartRequested = async () =>
        {
            await service.StopAsync();
            service.State = service.State with { AgentStartedAt = started.AddSeconds(5), AgentProcessId = 200 };
            service.StartAgain();
        };
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);

        var result = await ServiceRestart.RestartAndWaitAsync(
            stopWait: TimeSpan.FromSeconds(5), comeBackWait: TimeSpan.FromSeconds(5));

        result.Outcome.ShouldBe(RestartOutcome.Restarted);
    }

    [Fact]
    public async Task RestartAndWait_SameProcessKeepsAnswering_IsNotReportedAsRestarted()
    {
        await using var service = new FakeStatusService(
            FakeStatusService.Snapshot() with { AgentStartedAt = DateTimeOffset.UtcNow, AgentProcessId = 100 });
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);

        var result = await ServiceRestart.RestartAndWaitAsync(
            stopWait: TimeSpan.FromSeconds(1), comeBackWait: TimeSpan.FromSeconds(1));

        result.Outcome.ShouldBe(RestartOutcome.DidNotStop);
    }

    [Fact]
    public async Task RestartAndWait_ServiceStopsAndNeverReturns_ReportsDidNotComeBack()
    {
        await using var service = new FakeStatusService();
        service.OnRestartRequested = service.StopAsync;
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);

        var result = await ServiceRestart.RestartAndWaitAsync(
            stopWait: TimeSpan.FromSeconds(5), comeBackWait: TimeSpan.FromSeconds(1));

        result.Outcome.ShouldBe(RestartOutcome.DidNotComeBack);
    }

    [Fact]
    public async Task RestartAndWait_ServiceNotRunning_PropagatesForFriendlyError()
    {
        using var _pipe = ServiceConnection.UsePipe($"otak-kvm-test-{Guid.NewGuid():N}");

        var ex = await Should.ThrowAsync<Exception>(() => ServiceRestart.RestartAndWaitAsync());

        FriendlyError.Describe(ex).ShouldBe(FriendlyError.ServiceUnavailable);
    }
}
