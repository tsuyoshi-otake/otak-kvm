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
