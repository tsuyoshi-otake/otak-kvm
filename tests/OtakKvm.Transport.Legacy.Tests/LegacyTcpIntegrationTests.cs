using System.Net;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

public class LegacyTcpIntegrationTests
{
    private const string Code = "1234567890ABCDEF";

    [Fact]
    public async Task ClientConnectsToServer_ExchangesMouseEvent()
    {
        var clock = new SystemClock();
        var serverCtx = new LegacyPeerContext(
            new MachineId(0xBBBB2222), "HOST-B", Code, clock);
        var clientCtx = new LegacyPeerContext(
            new MachineId(0xAAAA1111), "HOST-A", Code, clock);

        await using var server = new LegacyTcpServer(
            serverCtx, new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();

        var port = server.LocalEndPoint.Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var connectTask = LegacyPeer.ConnectAsync("127.0.0.1", port, clientCtx, ct: cts.Token);
        var acceptTask = server.AcceptedPeers.ReadAsync(cts.Token).AsTask();

        await using var clientPeer = await connectTask;
        await using var serverPeer = await acceptTask;

        clientPeer.State.ShouldBe(PeerState.Connected);
        serverPeer.State.ShouldBe(PeerState.Connected);
        clientPeer.Id.ShouldBe(serverCtx.SelfId);
        serverPeer.Id.ShouldBe(clientCtx.SelfId);
        clientPeer.DisplayName.ShouldBe("HOST-B");
        serverPeer.DisplayName.ShouldBe("HOST-A");

        await clientPeer.SendAsync(
            new MouseMoveEvent
            {
                Origin = clientCtx.SelfId,
                Target = MachineId.None,
                TimestampUnixNs = clock.UnixNanosNow(),
                DeltaX = 0,
                DeltaY = 0,
                Absolute = true,
                VirtualX = 30000,
                VirtualY = 15000,
            },
            cts.Token);

        // Server should observe the event via its Incoming channel.
        // The peer sends a Hello + periodic Heartbeats right after the
        // handshake; skip them when looking for the MouseMoveEvent.
        MouseMoveEvent? move = null;
        while (move is null)
        {
            var received = await serverPeer.Incoming.ReadAsync(cts.Token);
            move = received as MouseMoveEvent;
        }

        move.VirtualX.ShouldBe(30000);
        move.VirtualY.ShouldBe(15000);
        move.Origin.ShouldBe(clientCtx.SelfId);
    }

    [Fact]
    public async Task WrongSecurityCode_ConnectFails()
    {
        var clock = new SystemClock();
        var serverCtx = new LegacyPeerContext(
            new MachineId(1), "HOST-B", Code, clock);
        var clientCtx = new LegacyPeerContext(
            new MachineId(2), "HOST-A", "WRONG-CODE-1234567890", clock);

        await using var server = new LegacyTcpServer(
            serverCtx, new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await Should.ThrowAsync<Exception>(async () =>
            await LegacyPeer.ConnectAsync("127.0.0.1", server.LocalEndPoint.Port, clientCtx, ct: cts.Token));
    }
}
