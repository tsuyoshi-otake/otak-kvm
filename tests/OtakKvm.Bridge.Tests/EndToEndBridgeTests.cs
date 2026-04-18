#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Net;
using System.Net.Quic;
using OtakKvm.Bridge;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;
using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Quic;

namespace OtakKvm.Bridge.Tests;

/// <summary>
/// End-to-end test that spins up a real QUIC native peer and a real MWB
/// legacy peer inside one process and verifies that a mouse move travelling
/// in from the QUIC side lands on the TCP side after going through the
/// bridge. This is the top-of-funnel validation for the tri-node mesh
/// scenario in DESIGN.md §15 (Win11 native A + Win11 native B + XP legacy).
/// </summary>
public class EndToEndBridgeTests
{
    [Fact]
    public async Task NativePeer_SendsMouseEvent_LegacyPeerReceives()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            return;   // libmsquic unavailable — inconclusive
        }

        const string LegacyCode = "1234567890ABCDEF";
        var clock = new SystemClock();

        // ---------- host (bridge process) side ----------
        var hostId = new MachineId(0xAAAA1111u);

        using var serverCert = SelfSignedCertificate.Generate("CN=host-native");

        await using var nativeServer = new NativeQuicServer(
            serverCert, hostId, "HOST",
            new IPEndPoint(IPAddress.Loopback, 0));
        await nativeServer.StartAsync();
        var nativePort = nativeServer.LocalEndPoint!.Port;

        var legacyServerCtx = new LegacyPeerContext(hostId, "HOST", LegacyCode, clock);
        await using var legacyServer = new LegacyTcpServer(
            legacyServerCtx, new IPEndPoint(IPAddress.Loopback, 0));
        legacyServer.Start();
        var legacyPort = legacyServer.LocalEndPoint.Port;

        using var router = new PacketRouter { SelfId = hostId };
        await using var bridge = new BridgeService(router);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // ---------- peer-B: native dialer ----------
        var nativePeerBId = new MachineId(0xBBBB2222u);
        using var nativeClientCert = SelfSignedCertificate.Generate("CN=peer-native");
        var nativeDialTask = NativeQuicClient.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, nativePort),
            nativeClientCert, nativePeerBId, "PEER-NATIVE",
            ct: cts.Token);

        var nativeAcceptTask = nativeServer.AcceptedPeers.ReadAsync(cts.Token).AsTask();

        await using var peerB_fromHost = await nativeAcceptTask;   // host sees peer B
        await using var peerB_fromPeer = await nativeDialTask;     // peer B's view of host

        // ---------- peer-X: legacy dialer ----------
        var legacyPeerXId = new MachineId(0xCCCC3333u);
        var legacyClientCtx = new LegacyPeerContext(legacyPeerXId, "PEER-LEGACY", LegacyCode, clock);
        var legacyDialTask = LegacyPeer.ConnectAsync(
            "127.0.0.1", legacyPort, legacyClientCtx, ct: cts.Token);
        var legacyAcceptTask = legacyServer.AcceptedPeers.ReadAsync(cts.Token).AsTask();

        await using var peerX_fromPeer = await legacyDialTask;
        await using var peerX_fromHost = await legacyAcceptTask;

        // ---------- wire the bridge ----------
        bridge.AttachPeer(peerB_fromHost);
        bridge.AttachPeer(peerX_fromHost);

        // ---------- act: send mouse event from native peer B ----------
        await peerB_fromPeer.SendAsync(
            new MouseMoveEvent
            {
                Origin = nativePeerBId,
                Target = MachineId.None,
                TimestampUnixNs = clock.UnixNanosNow(),
                DeltaX = 0, DeltaY = 0, Absolute = true,
                VirtualX = 44000, VirtualY = 33000,
            },
            cts.Token);

        // ---------- assert: legacy peer X receives it via the bridge ----------
        InputEvent received = null!;
        while (true)
        {
            received = await peerX_fromPeer.Incoming.ReadAsync(cts.Token);
            // Filter out the auto-emitted PeerHelloEvent/Heartbeat from
            // the MWB handshake so we don't fail on leading peer lifecycle
            // packets.
            if (received is MouseMoveEvent)
            {
                break;
            }
        }

        var m = received.ShouldBeOfType<MouseMoveEvent>();
        m.VirtualX.ShouldBe(44000);
        m.VirtualY.ShouldBe(33000);
        m.Origin.ShouldBe(nativePeerBId);
    }
}
