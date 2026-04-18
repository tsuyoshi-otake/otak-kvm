#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Net;
using System.Net.Quic;
using OtakKvm.Core;
using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Quic;

namespace OtakKvm.Transport.Native.Tests;

public class NativeQuicLoopbackTests
{
    [Fact]
    public async Task ClientConnectsAndExchangesEvent()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            // libmsquic not available — treat as inconclusive skip.
            return;
        }

        using var serverCert = SelfSignedCertificate.Generate("CN=server-test");
        using var clientCert = SelfSignedCertificate.Generate("CN=client-test");

        var serverId = new MachineId(0xBBBB2222u);
        var clientId = new MachineId(0xAAAA1111u);

        await using var server = new NativeQuicServer(
            serverCert, serverId, "HOST-B",
            new IPEndPoint(IPAddress.Loopback, 0));
        await server.StartAsync();

        var port = server.LocalEndPoint!.Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var dialTask = NativeQuicClient.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, port),
            clientCert, clientId, "HOST-A",
            ct: cts.Token);
        var acceptTask = server.AcceptedPeers.ReadAsync(cts.Token).AsTask();

        await using var clientPeer = await dialTask;
        await using var serverPeer = await acceptTask;

        clientPeer.Id.ShouldBe(serverId);
        serverPeer.Id.ShouldBe(clientId);
        clientPeer.DisplayName.ShouldBe("HOST-B");
        serverPeer.DisplayName.ShouldBe("HOST-A");

        await clientPeer.SendAsync(
            new MouseMoveEvent
            {
                Origin = clientId,
                Target = MachineId.None,
                TimestampUnixNs = 42L,
                DeltaX = 0,
                DeltaY = 0,
                Absolute = true,
                VirtualX = 21000,
                VirtualY = 48000,
            },
            cts.Token);

        var received = await serverPeer.Incoming.ReadAsync(cts.Token);
        var m = received.ShouldBeOfType<MouseMoveEvent>();
        m.VirtualX.ShouldBe(21000);
        m.VirtualY.ShouldBe(48000);
        m.Origin.ShouldBe(clientId);
    }
}
