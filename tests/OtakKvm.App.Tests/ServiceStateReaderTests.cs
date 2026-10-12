using OtakKvm.App.ViewModels;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.App.Tests;

/// <summary>
/// The tray's state poll (#16) asks on the push connection it already holds
/// and opens a connection of its own only when it has none or that one closed.
/// </summary>
public class ServiceStateReaderTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task WithASharedConnection_PollsOpenNoConnectionOfTheirOwn()
    {
        await using var service = new FakeStatusService();
        await using var shared = await Connect(service.Pipe);
        var connects = 0;

        for (var i = 0; i < 5; i++)
        {
            var state = await ServiceStateReader.ReadAsync(shared, () =>
            {
                connects++;
                return Connect(service.Pipe);
            });
            state.SelfName.ShouldBe("test-pc");
        }

        connects.ShouldBe(0);
    }

    [Fact]
    public async Task WithoutASharedConnection_OpensOneForThePoll_AndClosesItAgain()
    {
        await using var service = new FakeStatusService();
        var connects = 0;
        OtakKvmServiceClient? opened = null;

        var state = await ServiceStateReader.ReadAsync(null, async () =>
        {
            connects++;
            return opened = await Connect(service.Pipe);
        });

        state.SelfName.ShouldBe("test-pc");
        connects.ShouldBe(1);

        // Not left open to pile up one pipe per poll.
        await Should.ThrowAsync<ObjectDisposedException>(opened!.GetStateAsync());
    }

    [Fact]
    public async Task ASharedConnectionThatClosed_FallsBackToAFreshOne()
    {
        // The Service restarted: the push connection's pipe is gone, the
        // new process answers on a new one.
        await using var service = new FakeStatusService();
        await using var shared = await Connect(service.Pipe);
        await service.StopAsync();
        service.StartAgain();
        var connects = 0;

        var state = await ServiceStateReader.ReadAsync(shared, () =>
        {
            connects++;
            return Connect(service.Pipe);
        });

        state.SelfName.ShouldBe("test-pc");
        connects.ShouldBe(1);
    }

    [Fact]
    public async Task ASharedConnectionDisposedByThePushLoop_FallsBackToAFreshOne()
    {
        await using var service = new FakeStatusService();
        var shared = await Connect(service.Pipe);
        await shared.DisposeAsync();
        var connects = 0;

        var state = await ServiceStateReader.ReadAsync(shared, () =>
        {
            connects++;
            return Connect(service.Pipe);
        });

        state.SelfName.ShouldBe("test-pc");
        connects.ShouldBe(1);
    }

    [Fact]
    public async Task AServiceThatDoesNotAnswer_TimesOutWithoutASecondConnection()
    {
        var pipe = $"otak-kvm-test-{Guid.NewGuid():N}";
        var never = new TaskCompletionSource<ServiceStatusSnapshot>();
        await using var server = new NdjsonRpcServer(pipe);
        server.RegisterMethod("getState", (_, _) => never.Task);
        server.Start();
        await using var shared = await OtakKvmServiceClient.ConnectAsync(
            Patience, TestContext.Current.CancellationToken, pipe, callTimeout: TimeSpan.FromMilliseconds(200));
        var connects = 0;

        await Should.ThrowAsync<TimeoutException>(ServiceStateReader.ReadAsync(shared, () =>
        {
            connects++;
            return Connect(pipe);
        }));

        connects.ShouldBe(0);
        never.TrySetCanceled();
    }

    [Fact]
    public async Task NoServiceAndNoSharedConnection_IsReportedAsUnavailable()
    {
        var missing = $"otak-kvm-test-{Guid.NewGuid():N}";

        await Should.ThrowAsync<ServiceUnavailableException>(ServiceStateReader.ReadAsync(null, () =>
            OtakKvmServiceClient.ConnectAsync(
                TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken, missing)));
    }

    private static Task<OtakKvmServiceClient> Connect(string pipe) =>
        OtakKvmServiceClient.ConnectAsync(Patience, TestContext.Current.CancellationToken, pipe);
}
