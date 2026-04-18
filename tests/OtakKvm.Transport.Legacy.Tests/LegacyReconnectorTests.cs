using System.Net;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

public class LegacyReconnectorTests
{
    private const string Code = "1234567890ABCDEF";

    [Fact]
    public void BackoffFor_FollowsLadder()
    {
        LegacyReconnector.BackoffFor(0).ShouldBe(TimeSpan.FromSeconds(1));
        LegacyReconnector.BackoffFor(1).ShouldBe(TimeSpan.FromSeconds(2));
        LegacyReconnector.BackoffFor(2).ShouldBe(TimeSpan.FromSeconds(4));
        LegacyReconnector.BackoffFor(3).ShouldBe(TimeSpan.FromSeconds(8));
        LegacyReconnector.BackoffFor(4).ShouldBe(TimeSpan.FromSeconds(16));
        LegacyReconnector.BackoffFor(5).ShouldBe(TimeSpan.FromSeconds(30));
        LegacyReconnector.BackoffFor(10).ShouldBe(TimeSpan.FromSeconds(30));
        LegacyReconnector.BackoffFor(-1).ShouldBe(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Reconnector_ReconnectsAfterServerDrop()
    {
        var clock = new SystemClock();
        var serverCtx = new LegacyPeerContext(
            new MachineId(0xBBBB2222u), "HOST-B", Code, clock);
        var clientCtx = new LegacyPeerContext(
            new MachineId(0xAAAA1111u), "HOST-A", Code, clock);

        await using var server = new LegacyTcpServer(
            serverCtx, new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var port = server.LocalEndPoint.Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connectedPeers = new List<LegacyPeer>();
        var connectedSem = new SemaphoreSlim(0);

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", port, clientCtx,
            async (peer, _) =>
            {
                connectedPeers.Add(peer);
                connectedSem.Release();
                await Task.CompletedTask;
            });

        reconnector.Start();

        // First connection
        await connectedSem.WaitAsync(cts.Token);
        connectedPeers.Count.ShouldBe(1);

        // Drop the server side of the first session — the reconnector
        // should notice and start the retry cycle.
        var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);
        await serverSide.DisposeAsync();

        // Because the first attempt succeeded, backoff starts at 1s. Add
        // a nudge via NotifyNetworkResume to short-circuit the wait.
        reconnector.NotifyNetworkResume();

        // Second connection after the drop
        await connectedSem.WaitAsync(cts.Token);
        connectedPeers.Count.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Reconnector_AgainstDeadPort_BacksOffAndRetries()
    {
        // Find an unused loopback port by binding then closing.
        int deadPort;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            deadPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }

        var clock = new SystemClock();
        var clientCtx = new LegacyPeerContext(
            new MachineId(0xAAAA1111u), "HOST-A", Code, clock);

        var attemptCount = 0;
        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", deadPort, clientCtx,
            (_, _) =>
            {
                Interlocked.Increment(ref attemptCount);
                return Task.CompletedTask;
            });

        reconnector.Start();

        // Let a few backoff cycles run, each should fail.
        // Resume-notify to keep delays short so the test stays quick.
        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(500);
            reconnector.NotifyNetworkResume();
        }

        // The dead port means the onConnected callback should never have
        // fired.
        attemptCount.ShouldBe(0);
    }
}
