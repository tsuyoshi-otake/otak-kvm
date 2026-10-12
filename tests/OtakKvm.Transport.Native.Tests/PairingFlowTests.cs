#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using OtakKvm.Core;
using OtakKvm.Transport.Native.Codec;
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PairingResponse_StaysReadable_WhenTheJoinerReadsLate(bool validPin)
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            return;
        }

        using var serverCert = SelfSignedCertificate.Generate("CN=inviter-late");
        using var clientCert = SelfSignedCertificate.Generate("CN=joiner-late");

        var serverStore = new PeerCertificateStore(
            Path.Combine(Path.GetTempPath(), $"pair-server-{Guid.NewGuid():N}.json"));
        var pairing = new PairingService();
        var invitation = pairing.CreateInvitation("INVITER");
        var pin = validPin ? invitation.Pin : invitation.Pin == "000000" ? "000001" : "000000";

        await using var server = new NativeQuicServer(
            serverCert, new MachineId(0x3333u), "INVITER",
            new IPEndPoint(IPAddress.Loopback, 0),
            pinnedPeers: serverStore,
            pairing: pairing);
        await server.StartAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // The joiner's side of NativeQuicClient.PairAsync, with a pause
        // before it reads the answer.
        await using var connection = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint!.Port),
            DefaultStreamErrorCode = 0x0A,
            DefaultCloseErrorCode = 0x0B,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = NativeQuicConstants.AlpnProtocols(),
                ClientCertificates = new X509CertificateCollection { clientCert },
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
        }, cts.Token);
        await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cts.Token);
        await stream.WriteAsync(NativeEventCodec.Encode(new PairingRequestEvent
        {
            Origin = new MachineId(0x4444u),
            Target = MachineId.None,
            TimestampUnixNs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
            Pin = pin,
            DisplayName = "JOINER",
        }), cts.Token);

        // A joiner on a loaded machine can be scheduled only after the
        // inviter has decided and answered. On acceptance the inviter has
        // already committed to the pairing, so the answer must still arrive.
        while (validPin && pairing.ActiveInvitations().Count > 0)
        {
            await Task.Delay(20, cts.Token);
        }
        await Task.Delay(TimeSpan.FromSeconds(1), cts.Token);

        var response = await NativeEventCodec.DecodeAsync(stream, cts.Token);

        var answer = response.ShouldBeOfType<PairingResponseEvent>();
        answer.Accepted.ShouldBe(validPin, answer.Reason);
        serverStore.Contains(PeerCertificateStore.ComputeFingerprint(clientCert)).ShouldBe(validPin);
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
