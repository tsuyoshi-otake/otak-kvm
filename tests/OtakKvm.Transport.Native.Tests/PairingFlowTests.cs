#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Net;
using System.Net.Quic;
using OtakKvm.Core;
using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Pairing;
using OtakKvm.Transport.Native.Quic;

namespace OtakKvm.Transport.Native.Tests;

public class PairingFlowTests
{
    [Fact]
    public async Task PairAsync_ValidPin_BothSidesPersistFingerprint()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            return;
        }

        using var serverCert = SelfSignedCertificate.Generate("CN=inviter");
        using var clientCert = SelfSignedCertificate.Generate("CN=joiner");

        var serverStore = new PeerCertificateStore(
            Path.Combine(Path.GetTempPath(), $"pair-server-{Guid.NewGuid():N}.json"));
        var clientStore = new PeerCertificateStore(
            Path.Combine(Path.GetTempPath(), $"pair-client-{Guid.NewGuid():N}.json"));
        var pairing = new PairingService();
        var invitation = pairing.CreateInvitation("INVITER");

        await using var server = new NativeQuicServer(
            serverCert, new MachineId(0x1111u), "INVITER",
            new IPEndPoint(IPAddress.Loopback, 0),
            pinnedPeers: serverStore,
            pairing: pairing);
        await server.StartAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var outcome = await NativeQuicClient.PairAsync(
            new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint!.Port),
            clientCert,
            new MachineId(0x2222u), "JOINER",
            invitation.Pin,
            clientStore,
            cts.Token);

        outcome.Paired.ShouldBeTrue();
        outcome.RemoteName.ShouldBe("INVITER");

        // Joiner recorded inviter's fingerprint
        clientStore.Contains(PeerCertificateStore.ComputeFingerprint(serverCert)).ShouldBeTrue();
        // Inviter recorded joiner's fingerprint
        serverStore.Contains(PeerCertificateStore.ComputeFingerprint(clientCert)).ShouldBeTrue();

        // Invitation was consumed
        pairing.ActiveInvitations().ShouldBeEmpty();
    }

    [Fact]
    public async Task PairAsync_WrongPin_IsRejectedWithReason()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            return;
        }

        using var serverCert = SelfSignedCertificate.Generate("CN=inviter-w");
        using var clientCert = SelfSignedCertificate.Generate("CN=joiner-w");

        var serverStore = new PeerCertificateStore(
            Path.Combine(Path.GetTempPath(), $"pair-server-{Guid.NewGuid():N}.json"));
        var clientStore = new PeerCertificateStore(
            Path.Combine(Path.GetTempPath(), $"pair-client-{Guid.NewGuid():N}.json"));
        var pairing = new PairingService();
        pairing.CreateInvitation("INVITER");   // active invitation but we'll send the wrong PIN

        await using var server = new NativeQuicServer(
            serverCert, new MachineId(0x1u), "INVITER",
            new IPEndPoint(IPAddress.Loopback, 0),
            pinnedPeers: serverStore,
            pairing: pairing);
        await server.StartAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var outcome = await NativeQuicClient.PairAsync(
            new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint!.Port),
            clientCert,
            new MachineId(0x2u), "JOINER",
            pin: "000000",   // not the real PIN
            clientStore,
            cts.Token);

        outcome.Paired.ShouldBeFalse();
        outcome.Reason.ShouldNotBeNullOrEmpty();
        clientStore.Snapshot().ShouldBeEmpty();
        serverStore.Snapshot().ShouldBeEmpty();
    }

    [Fact]
    public void PairingService_ExpiredInvitation_IsRejected()
    {
        var now = DateTimeOffset.UtcNow;
        var pairing = new PairingService(
            now: () => now,
            ttl: TimeSpan.FromSeconds(10));

        var invitation = pairing.CreateInvitation("x");
        now = invitation.ExpiresAtUtc + TimeSpan.FromSeconds(1);   // time travel

        pairing.TryConsume(invitation.Pin, out _).ShouldBeFalse();
        pairing.ActiveInvitations().ShouldBeEmpty();
    }

    [Fact]
    public void PairingService_PinIsSingleUse()
    {
        var pairing = new PairingService();
        var invitation = pairing.CreateInvitation("x");

        pairing.TryConsume(invitation.Pin, out _).ShouldBeTrue();
        pairing.TryConsume(invitation.Pin, out _).ShouldBeFalse();
    }
}
