using System.Diagnostics;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.Ipc.Tests;

/// <summary>
/// Bounded-wait contract of <see cref="OtakKvmServiceClient"/>: a Service
/// that is missing or that accepted the pipe but never answers must turn
/// into a distinguishable exception within a bounded time, never a hang.
/// </summary>
public class ServiceClientTimeoutTests
{
    private static string UniquePipeName() =>
        $"otak-kvm-test-{Guid.NewGuid():N}";

    [Fact]
    public async Task Call_ToHungServer_ThrowsTimeoutWithinBound()
    {
        var pipeName = UniquePipeName();
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new NdjsonRpcServer(pipeName);
        // Accepts the call and never answers until the test ends.
        server.RegisterMethod<string>("ping", (_, _) => release.Task);
        server.Start();

        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(5),
                pipeName: pipeName,
                callTimeout: TimeSpan.FromMilliseconds(300));

            var sw = Stopwatch.StartNew();
            var call = client.PingAsync();
            // Guard the test itself so a regression fails instead of hanging the run.
            var finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(10)));
            sw.Stop();

            finished.ShouldBeSameAs(call, "PingAsync against a hung server did not complete within 10 s");
            var ex = await Should.ThrowAsync<TimeoutException>(call);
            ex.Message.ShouldContain("ping");
            sw.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult("pong");
        }
    }

    [Fact]
    public async Task Call_CancelledByCaller_ThrowsOperationCanceled_NotTimeout()
    {
        var pipeName = UniquePipeName();
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new NdjsonRpcServer(pipeName);
        server.RegisterMethod<string>("ping", (_, _) => release.Task);
        server.Start();

        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(5),
                pipeName: pipeName,
                callTimeout: TimeSpan.FromSeconds(30));

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var ex = await Should.ThrowAsync<OperationCanceledException>(client.PingAsync(cts.Token));
            ex.ShouldNotBeOfType<TimeoutException>();
        }
        finally
        {
            release.TrySetResult("pong");
        }
    }

    // The server answers one request per connection at a time, so a timed-out
    // connection stays blocked behind the hung request. The recovery contract
    // is "dispose and reconnect": a fresh connection must work immediately.
    [Fact]
    public async Task NewConnection_Works_AfterACallTimedOut()
    {
        var pipeName = UniquePipeName();
        var calls = 0;
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new NdjsonRpcServer(pipeName);
        // First call hangs, later calls answer immediately.
        server.RegisterMethod<string>("ping", (_, _) =>
            Interlocked.Increment(ref calls) == 1 ? release.Task : Task.FromResult("pong"));
        server.Start();

        try
        {
            await using (var hung = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(5),
                pipeName: pipeName,
                callTimeout: TimeSpan.FromMilliseconds(300)))
            {
                var call = hung.PingAsync();
                var finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(10)));
                finished.ShouldBeSameAs(call, "PingAsync against a hung server did not complete within 10 s");
                await Should.ThrowAsync<TimeoutException>(call);
            }

            await using var fresh = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(5),
                pipeName: pipeName,
                callTimeout: TimeSpan.FromSeconds(5));
            (await fresh.PingAsync()).ShouldBe("pong");
        }
        finally
        {
            release.TrySetResult("late");
        }
    }

    [Fact]
    public async Task Connect_WithNoServer_ThrowsServiceUnavailableWithinBound()
    {
        var sw = Stopwatch.StartNew();
        var ex = await Should.ThrowAsync<ServiceUnavailableException>(
            OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromMilliseconds(300),
                pipeName: UniquePipeName()));
        sw.Stop();

        ex.InnerException.ShouldBeAssignableTo<OperationCanceledException>();
        sw.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Connect_CancelledByCaller_ThrowsOperationCanceled_NotServiceUnavailable()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var ex = await Should.ThrowAsync<OperationCanceledException>(
            OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(5),
                ct: cts.Token,
                pipeName: UniquePipeName()));
        ex.ShouldNotBeOfType<ServiceUnavailableException>();
    }
}
