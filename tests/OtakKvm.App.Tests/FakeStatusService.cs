using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.App.Tests;

/// <summary>
/// A stand-in Service on a private pipe answering <c>ping</c>, <c>getState</c>
/// and <c>restartService</c>. <see cref="StopAsync"/> and <see cref="StartAgain"/>
/// simulate the process going away and coming back on the same pipe.
/// </summary>
internal sealed class FakeStatusService : IAsyncDisposable
{
    private NdjsonRpcServer? _server;
    private int _restartCalls;

    public FakeStatusService(ServiceStatusSnapshot? state = null)
    {
        State = state ?? Snapshot();
        StartAgain();
    }

    public string Pipe { get; } = $"otak-kvm-test-{Guid.NewGuid():N}";

    public ServiceStatusSnapshot State { get; set; }

    public int RestartCalls => Volatile.Read(ref _restartCalls);

    /// <summary>Run 500 ms after a <c>restartService</c> request has been answered.</summary>
    public Func<Task>? OnRestartRequested { get; set; }

    public static ServiceStatusSnapshot Snapshot(
        bool captureEnabled = true, params PeerSnapshot[] peers) =>
        new(
            SelfId: 0x12345678u,
            SelfName: "test-pc",
            NativeEndpoint: "0.0.0.0:15201",
            LegacyEndpoint: "0.0.0.0:15101",
            MdnsInstance: "test-pc-12345678",
            CaptureEnabled: captureEnabled,
            Peers: peers,
            LegacySecurityCodeConfigured: true);

    public void StartAgain()
    {
        var server = new NdjsonRpcServer(Pipe);
        server.RegisterMethod("ping", (_, _) => Task.FromResult("pong"));
        server.RegisterMethod("getState", (_, _) => Task.FromResult(State));
        server.RegisterMethod("restartService", (_, _) =>
        {
            Interlocked.Increment(ref _restartCalls);
            if (OnRestartRequested is { } hook)
            {
                // Like KvmWorker's handler: answer first, act 500 ms later.
                // Acting at once can close the pipe before the answer is written.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(500);
                    await hook();
                });
            }

            return Task.FromResult(true);
        });
        server.Start();
        _server = server;
        TestPipe.WaitUntilListening(Pipe);
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _server, null) is { } server)
        {
            await server.DisposeAsync();
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
