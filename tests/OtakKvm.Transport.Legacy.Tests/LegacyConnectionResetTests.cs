using System.Net;
using System.Net.Sockets;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// Abortive (RST) drops — the shape a real LAN peer produces when it
/// sleeps, loses Wi-Fi, or the TCP retransmission timer fires (10060).
/// A graceful FIN from <see cref="LegacyPeer.DisposeAsync"/> on the server
/// side does not exercise the client's cleanup against a dead socket.
/// </summary>
public class LegacyConnectionResetTests
{
    private const string Code = "1234567890ABCDEF";

    [Fact]
    public async Task DisposeAsync_AfterConnectionReset_DoesNotThrow()
    {
        var clock = new SystemClock();
        var serverCtx = new LegacyPeerContext(new MachineId(0xBBBB2222u), "HOST-B", Code, clock);
        var clientCtx = new LegacyPeerContext(new MachineId(0xAAAA1111u), "HOST-A", Code, clock);

        await using var server = new LegacyTcpServer(serverCtx, new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        await using var proxy = new ResettingTcpProxy(server.LocalEndPoint.Port);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var peer = await LegacyPeer.ConnectAsync("127.0.0.1", proxy.Port, clientCtx, ct: cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);

        proxy.ResetAllClients();
        await peer.Incoming.Completion.WaitAsync(cts.Token);
        peer.State.ShouldBe(PeerState.Lost);

        await Should.NotThrowAsync(async () => await peer.DisposeAsync());
        // Second dispose (reconnector finally + drop detector race) is a no-op.
        await Should.NotThrowAsync(async () => await peer.DisposeAsync());
    }

    [Fact]
    public async Task Reconnector_ReconnectsAfterConnectionReset()
    {
        var clock = new SystemClock();
        var serverCtx = new LegacyPeerContext(new MachineId(0xBBBB2222u), "HOST-B", Code, clock);
        var clientCtx = new LegacyPeerContext(new MachineId(0xAAAA1111u), "HOST-A", Code, clock);

        await using var server = new LegacyTcpServer(serverCtx, new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        await using var proxy = new ResettingTcpProxy(server.LocalEndPoint.Port);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var connected = new SemaphoreSlim(0);
        var connectCount = 0;

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", proxy.Port, clientCtx,
            (_, _) =>
            {
                Interlocked.Increment(ref connectCount);
                connected.Release();
                return Task.CompletedTask;
            });
        reconnector.Start();

        await connected.WaitAsync(cts.Token);
        proxy.ResetAllClients();

        // No NotifyNetworkResume nudging: the loop must reach its own
        // backoff (1 s after a successful session) and redial on its own.
        await connected.WaitAsync(cts.Token);
        connectCount.ShouldBeGreaterThanOrEqualTo(2);
    }
}
