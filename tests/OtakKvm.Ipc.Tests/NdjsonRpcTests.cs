using System.IO.Pipes;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.Ipc.Tests;

public class NdjsonRpcTests
{
    private static string UniquePipeName() =>
        $"otak-kvm-test-{Guid.NewGuid():N}";

    [Fact]
    public async Task Ping_RoundTrips()
    {
        var pipeName = UniquePipeName();
        await using var server = new NdjsonRpcServer(pipeName);
        server.RegisterMethod<string>("ping", (_, _) => Task.FromResult("pong"));
        server.Start();

        await using var client = await NdjsonRpcClient.ConnectAsync(
            pipeName, TimeSpan.FromSeconds(5));
        var result = await client.CallAsync<string>("ping");
        result.ShouldBe("pong");
    }

    [Fact]
    public async Task Start_ReturnsWithThePipeThere()
    {
        // On a 2-core machine with a busy pool, a pipe created later on the
        // pool may come too late for a client.
        for (var i = 0; i < 20; i++)
        {
            var pipeName = UniquePipeName();
            await using var server = new NdjsonRpcServer(pipeName);
            server.Start();

            await using var client = new NamedPipeClientStream(
                ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            client.Connect(0);      // one try, no waiting
            client.IsConnected.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task Connect_ReachesTheServer_WhileManyOthersWaitForAMissingPipe()
    {
        // More waiting clients than the pool has threads: if each one held a
        // thread while it waits, the last client could not even start.
        var pipeName = UniquePipeName();
        await using var server = new NdjsonRpcServer(pipeName);
        server.Start();
        using var stopWaiting = new CancellationTokenSource();
        var missing = UniquePipeName();
        Task<NdjsonRpcClient>[] waiting = [];

        try
        {
            // From a thread of its own, so the pool takes the work in this
            // order; work queued on a pool thread is taken newest first.
            await using var client = await Task.Factory.StartNew(
                () =>
                {
                    waiting = [.. Enumerable.Range(0, Environment.ProcessorCount + 8)
                        .Select(_ => NdjsonRpcClient.ConnectAsync(missing, TimeSpan.FromMinutes(1), stopWaiting.Token))];
                    return NdjsonRpcClient.ConnectAsync(pipeName, TimeSpan.FromSeconds(2));
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
        }
        finally
        {
            stopWaiting.Cancel();
            foreach (var one in waiting)
            {
                await Should.ThrowAsync<OperationCanceledException>(one);
            }
        }
    }

    [Fact]
    public async Task TypedSnapshot_RoundTrips()
    {
        var pipeName = UniquePipeName();
        await using var server = new NdjsonRpcServer(pipeName);
        server.RegisterMethod<ServiceStatusSnapshot>("getState", (_, _) =>
            Task.FromResult(new ServiceStatusSnapshot(
                SelfId: 0xFEEDBEEFu,
                SelfName: "TEST-HOST",
                NativeEndpoint: "[::]:15201",
                LegacyEndpoint: "0.0.0.0:15099",
                MdnsInstance: "TEST-HOST-FEEDBEEF",
                CaptureEnabled: true,
                Peers:
                [
                    new PeerSnapshot(1u, "A", "Native", "Connected"),
                    new PeerSnapshot(2u, "B", "Legacy", "Lost"),
                ])));
        server.Start();

        await using var client = await OtakKvmServiceClient.ConnectAsync(
            connectTimeout: TimeSpan.FromSeconds(5), pipeName: pipeName);
        var snapshot = await client.GetStateAsync();

        snapshot.SelfId.ShouldBe(0xFEEDBEEFu);
        snapshot.SelfName.ShouldBe("TEST-HOST");
        snapshot.NativeEndpoint.ShouldBe("[::]:15201");
        snapshot.LegacyEndpoint.ShouldBe("0.0.0.0:15099");
        snapshot.MdnsInstance.ShouldBe("TEST-HOST-FEEDBEEF");
        snapshot.CaptureEnabled.ShouldBeTrue();
        snapshot.Peers.Count.ShouldBe(2);
        snapshot.Peers[0].Name.ShouldBe("A");
        snapshot.Peers[0].Kind.ShouldBe("Native");
        snapshot.Peers[1].Name.ShouldBe("B");
        snapshot.Peers[1].State.ShouldBe("Lost");
    }

    [Fact]
    public async Task DisposingTheServerRightAfterAConnect_StillHangsUpOnThatClient()
    {
        // The accepted pipe's serving task used to take the server's token:
        // a dispose before the task ran cancelled it unrun, the pipe stayed
        // open, and the client's next call hung until its timeout instead of
        // failing at once (found by the tray's poll tests, #16).
        for (var i = 0; i < 20; i++)
        {
            var pipeName = UniquePipeName();
            var server = new NdjsonRpcServer(pipeName);
            server.RegisterMethod<string>("ping", (_, _) => Task.FromResult("pong"));
            server.Start();
            await using var client = await NdjsonRpcClient.ConnectAsync(
                pipeName, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await server.DisposeAsync();

            using var patience = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            patience.CancelAfter(TimeSpan.FromSeconds(5));
            await Should.ThrowAsync<IOException>(client.CallAsync<string>("ping", ct: patience.Token));
        }
    }

    [Fact]
    public async Task MethodNotFound_ThrowsRpcException()
    {
        var pipeName = UniquePipeName();
        await using var server = new NdjsonRpcServer(pipeName);
        server.Start();

        await using var client = await NdjsonRpcClient.ConnectAsync(
            pipeName, TimeSpan.FromSeconds(5));
        var ex = await Should.ThrowAsync<RpcException>(async () =>
            await client.CallAsync<string>("nonexistent"));
        ex.Code.ShouldBe(RpcErrorCode.MethodNotFound);
    }

    [Fact]
    public async Task Notification_FromServer_ReachesClient()
    {
        var pipeName = UniquePipeName();
        await using var server = new NdjsonRpcServer(pipeName);
        server.RegisterMethod<string>("ping", (_, _) => Task.FromResult("pong"));
        server.Start();

        await using var client = await NdjsonRpcClient.ConnectAsync(
            pipeName, TimeSpan.FromSeconds(5));

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.NotificationReceived += (_, e) =>
        {
            if (e.Method == "hotkeyFired"
                && e.Params is { } p
                && p.TryGetProperty("action", out var a))
            {
                tcs.TrySetResult(a.GetString() ?? "");
            }
        };

        await client.CallAsync<string>("ping");
        await server.NotifyAsync("hotkeyFired", new { action = "ShowSettings" });

        var seen = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        seen.ShouldBe("ShowSettings");
    }

    [Fact]
    public async Task MethodThrows_SurfacesAsInternalError()
    {
        var pipeName = UniquePipeName();
        await using var server = new NdjsonRpcServer(pipeName);
        server.RegisterMethod<string>("boom",
            (_, _) => throw new InvalidOperationException("kaboom"));
        server.Start();

        await using var client = await NdjsonRpcClient.ConnectAsync(
            pipeName, TimeSpan.FromSeconds(5));
        var ex = await Should.ThrowAsync<RpcException>(async () =>
            await client.CallAsync<string>("boom"));
        ex.Code.ShouldBe(RpcErrorCode.InternalError);
        ex.Message.ShouldBe("kaboom");
    }
}
