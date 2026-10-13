#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Net;
using System.Net.Quic;
using System.Security.Authentication;
using OtakKvm.Core;
using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Pairing;
using OtakKvm.Transport.Native.Quic;

namespace OtakKvm.Transport.Native.Tests;

public class NativeQuicPinningTests
{
    [Fact]
    public async Task PinnedServer_AcceptsPairedClient()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var serverCert = SelfSignedCertificate.Generate("CN=server-pinned");
        using var clientCert = SelfSignedCertificate.Generate("CN=client-pinned");

        var serverStore = new PeerCertificateStore(
            Path.Combine(Path.GetTempPath(), $"pin-{Guid.NewGuid():N}.json"));
        serverStore.Upsert(new PairedPeer(
            Id: 0x2u,   // the client's MachineId: its hello must name it (#27)
            Name: "paired",
            FingerprintHex: PeerCertificateStore.ComputeFingerprint(clientCert),
            PairedAtUnixSeconds: 0));

        var serverId = new MachineId(0x1u);
        var clientId = new MachineId(0x2u);

        await using var server = new NativeQuicServer(
            serverCert, serverId, "SERVER",
            new IPEndPoint(IPAddress.Loopback, 0),
            pinnedPeers: serverStore);
        await server.StartAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var dial = NativeQuicClient.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint!.Port),
            clientCert, clientId, "CLIENT",
            ct: cts.Token);
        var accept = server.AcceptedPeers.ReadAsync(cts.Token).AsTask();

        await using var clientPeer = await dial;
        await using var serverPeer = await accept;

        clientPeer.Id.ShouldBe(serverId);
        serverPeer.Id.ShouldBe(clientId);
    }

    [Fact]
    public async Task PinnedServer_RejectsUnpairedClient()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var serverCert = SelfSignedCertificate.Generate("CN=server-pinned-2");
        using var unpairedCert = SelfSignedCertificate.Generate("CN=unpaired-client");

        // Server pins some other fingerprint — definitely not the client's.
        var serverStore = new PeerCertificateStore(
            Path.Combine(Path.GetTempPath(), $"pin-{Guid.NewGuid():N}.json"));
        serverStore.Upsert(new PairedPeer(
            Id: 0xDEADu,
            Name: "not this one",
            FingerprintHex: new string('0', 64),
            PairedAtUnixSeconds: 0));

        await using var server = new NativeQuicServer(
            serverCert, new MachineId(0x1u), "SERVER",
            new IPEndPoint(IPAddress.Loopback, 0),
            pinnedPeers: serverStore);
        await server.StartAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Should.ThrowAsync<Exception>(async () =>
            await NativeQuicClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint!.Port),
                unpairedCert, new MachineId(0x2u), "CLIENT",
                ct: cts.Token));
    }

    [Fact]
    public async Task PinnedClient_AcceptsPairedServer()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var serverCert = SelfSignedCertificate.Generate("CN=server-for-pinned-client");
        using var clientCert = SelfSignedCertificate.Generate("CN=pinned-client");

        var clientStore = new PeerCertificateStore(
            Path.Combine(Path.GetTempPath(), $"pin-{Guid.NewGuid():N}.json"));
        clientStore.Upsert(new PairedPeer(
            Id: 0x1u,
            Name: "paired server",
            FingerprintHex: PeerCertificateStore.ComputeFingerprint(serverCert),
            PairedAtUnixSeconds: 0));

        var serverId = new MachineId(0x1u);
        var clientId = new MachineId(0x2u);

        await using var server = new NativeQuicServer(
            serverCert, serverId, "SERVER",
            new IPEndPoint(IPAddress.Loopback, 0));
        await server.StartAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var dial = NativeQuicClient.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint!.Port),
            clientCert, clientId, "CLIENT",
            ct: cts.Token,
            pinnedPeers: clientStore);
        var accept = server.AcceptedPeers.ReadAsync(cts.Token).AsTask();

        await using var clientPeer = await dial;
        await using var serverPeer = await accept;

        clientPeer.Id.ShouldBe(serverId);
        serverPeer.Id.ShouldBe(clientId);
    }

    [Fact]
    public async Task PinnedClient_RejectsUnpairedServer()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var serverCert = SelfSignedCertificate.Generate("CN=unpaired-server");
        using var clientCert = SelfSignedCertificate.Generate("CN=pinned-client-2");

        // The client pins some other fingerprint — definitely not the server's.
        var clientStore = new PeerCertificateStore(
            Path.Combine(Path.GetTempPath(), $"pin-{Guid.NewGuid():N}.json"));
        clientStore.Upsert(new PairedPeer(
            Id: 0xDEADu,
            Name: "not this one",
            FingerprintHex: new string('0', 64),
            PairedAtUnixSeconds: 0));

        await using var server = new NativeQuicServer(
            serverCert, new MachineId(0x1u), "SERVER",
            new IPEndPoint(IPAddress.Loopback, 0));
        await server.StartAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Should.ThrowAsync<AuthenticationException>(async () =>
            await NativeQuicClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint!.Port),
                clientCert, new MachineId(0x2u), "CLIENT",
                ct: cts.Token,
                pinnedPeers: clientStore));
    }
}
