#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Pairing;
using OtakKvm.Transport.Native.Quic;

namespace OtakKvm.Transport.Native.Tests;

/// <summary>
/// #30: what a client can make the native listener hold before it is a
/// session is bounded (a deadline, a frame limit, a cap on waiting
/// connections), and the listener keeps serving after a client fails.
/// </summary>
public sealed class NativeQuicServerLimitsTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(0)]   // opens a stream and sends nothing
    [InlineData(2)]   // half a length prefix
    public async Task ClientThatStallsBeforeItsFirstFrame_IsClosedAtTheDeadline(int bytesSent)
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=limits-stall");
        var log = new DiagnosticLogCapture();
        await using var server = await StartServerAsync(
            serverCert, log, limits: new NativeQuicServerLimits(TimeSpan.FromMilliseconds(500), 16));

        await using var client = await ConnectRawAsync(server.LocalEndPoint!);
        var sinceConnected = Stopwatch.StartNew();
        await using var stream = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional);
        if (bytesSent > 0)
        {
            await stream.WriteAsync(new byte[bytesSent]);
            await stream.FlushAsync();
        }

        await ExpectClosedByTheServerAsync(client);

        sinceConnected.Elapsed.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(300));
        await WaitUntilAsync(() => server.PendingHandshakes == 0);
        Rejections(log).ShouldHaveSingleItem().Prop<string>("Reason").ShouldBe("HandshakeTimeout");
    }

    [Fact]
    public async Task FirstFrameLongerThan4KiB_IsClosedWithoutWaitingForIt()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=limits-oversize");
        var log = new DiagnosticLogCapture();
        await using var server = await StartServerAsync(
            serverCert, log, limits: new NativeQuicServerLimits(TimeSpan.FromSeconds(30), 16));

        await using var client = await ConnectRawAsync(server.LocalEndPoint!);
        var sinceSent = Stopwatch.StartNew();
        await using var stream = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional);
        await stream.WriteAsync(LengthPrefix(5000));
        await stream.FlushAsync();

        await ExpectClosedByTheServerAsync(client);

        sinceSent.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => server.PendingHandshakes == 0);
        Rejections(log).ShouldHaveSingleItem().Prop<string>("Reason").ShouldBe("InvalidHello");
    }

    [Fact]
    public async Task FailedTlsHandshakes_DoNotStopTheListener()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=limits-tls-server");
        using var pairedCert = SelfSignedCertificate.Generate("CN=limits-tls-paired");
        using var strangerCert = SelfSignedCertificate.Generate("CN=limits-tls-stranger");
        var store = new PeerCertificateStore(Path.Combine(Path.GetTempPath(), $"pin-{Guid.NewGuid():N}.json"));
        store.Upsert(new PairedPeer(0x2u, "paired", PeerCertificateStore.ComputeFingerprint(pairedCert), 0));
        var log = new DiagnosticLogCapture();
        await using var server = await StartServerAsync(serverCert, log, pinnedPeers: store);

        for (var i = 0; i < 3; i++)
        {
            using var attempt = new CancellationTokenSource(Patience);
            await Should.ThrowAsync<Exception>(async () =>
                await NativeQuicClient.ConnectAsync(
                    server.LocalEndPoint!, strangerCert, new MachineId(0x3u), "STRANGER", ct: attempt.Token));
        }

        await ExpectServedAsync(server, pairedCert);

        // One line per Reason and minute: the certificate check names the
        // client (#27), the accept loop then sees the failed handshake.
        var rejections = Rejections(log);
        rejections.Select(r => r.Prop<string>("Reason")).ShouldBe(["NotPaired", "HandshakeFailed"], ignoreOrder: true);
        var notPaired = rejections.Single(r => r.Prop<string>("Reason") == "NotPaired");
        notPaired.Level.ShouldBe(LogLevel.Warning);
        notPaired.Prop<string?>("Endpoint").ShouldNotBeNullOrEmpty();
        rejections.Single(r => r.Prop<string>("Reason") == "HandshakeFailed").Level.ShouldBe(LogLevel.Information);
    }

    // The client gives up on the handshake (it refuses our certificate): a
    // routine refusal, not an Error, and the listener goes on.
    [Fact]
    public async Task ClientThatRefusesOurCertificate_IsAHandshakeFailure_AndTheNextClientIsServed()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=limits-refusing-client");
        using var clientCert = SelfSignedCertificate.Generate("CN=limits-refusing-client-ok");
        var log = new DiagnosticLogCapture();
        await using var server = await StartServerAsync(serverCert, log);

        using (var attempt = new CancellationTokenSource(Patience))
        {
            await Should.ThrowAsync<Exception>(async () =>
            {
                await using var refusing = await ConnectRawAsync(
                    server.LocalEndPoint!, acceptServerCertificate: false, ct: attempt.Token);
            });
        }

        await WaitUntilAsync(() => Rejections(log).Count > 0);   // the client can learn of it first
        var rejection = Rejections(log).ShouldHaveSingleItem();
        rejection.Prop<string>("Reason").ShouldBe("HandshakeFailed");
        rejection.Level.ShouldBe(LogLevel.Information);
        await ExpectServedAsync(server, clientCert);
    }

    [Fact]
    public async Task SubnetRefusal_HappensBeforeTheCertificate_AndTheNextClientIsServed()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=limits-subnet");
        using var clientCert = SelfSignedCertificate.Generate("CN=limits-subnet-client");
        var allowed = 0;
        var log = new DiagnosticLogCapture();
        await using var server = await StartServerAsync(
            serverCert, log, inboundValidator: _ => Volatile.Read(ref allowed) == 1);

        var sawCertificate = false;
        using (var attempt = new CancellationTokenSource(Patience))
        {
            await Should.ThrowAsync<Exception>(async () =>
            {
                await using var refused = await ConnectRawAsync(
                    server.LocalEndPoint!, onServerCertificate: () => sawCertificate = true, ct: attempt.Token);
            });
        }

        sawCertificate.ShouldBeFalse();
        await WaitUntilAsync(() => Rejections(log).Count > 0);   // the client can learn of it first
        var rejection = Rejections(log).ShouldHaveSingleItem();
        rejection.Prop<string>("Reason").ShouldBe("SubnetPolicy");
        rejection.Level.ShouldBe(LogLevel.Warning);
        rejection.Prop<string>("Endpoint").ShouldNotBeNullOrEmpty();

        Volatile.Write(ref allowed, 1);
        await ExpectServedAsync(server, clientCert);
    }

    [Fact]
    public async Task PendingCap_RefusesExtraClients_UntilASlotIsFree()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=limits-cap");
        using var clientCert = SelfSignedCertificate.Generate("CN=limits-cap-client");
        var log = new DiagnosticLogCapture();
        await using var server = await StartServerAsync(
            serverCert, log, limits: new NativeQuicServerLimits(TimeSpan.FromSeconds(30), 1));

        var holder = await ConnectRawAsync(server.LocalEndPoint!);
        try
        {
            await WaitUntilAsync(() => server.PendingHandshakes == 1);

            await using var extra = await ConnectRawAsync(server.LocalEndPoint!);
            await ExpectClosedByTheServerAsync(extra);

            server.PendingHandshakes.ShouldBe(1);
            Rejections(log).ShouldHaveSingleItem().Prop<string>("Reason").ShouldBe("ServerBusy");
        }
        finally
        {
            await holder.CloseAsync(0x00);
            await holder.DisposeAsync();
        }

        await WaitUntilAsync(() => server.PendingHandshakes == 0);
        await ExpectServedAsync(server, clientCert);
        server.PendingHandshakes.ShouldBe(0);
    }

    // A failed handshake can also surface as a bare QuicException (for
    // example a handshake timeout), which a loopback test cannot cause on
    // demand; only an unexpected exception is an Error with a back-off.
    [Fact]
    public void AcceptFailures_AreClassified()
    {
        NativeQuicServer.ClassifyAcceptFailure(new QuicException(QuicError.ConnectionTimeout, null, "timeout"))
            .ShouldBe("HandshakeFailed");
        NativeQuicServer.ClassifyAcceptFailure(new QuicException(QuicError.ConnectionAborted, 0x0B, "aborted"))
            .ShouldBe("HandshakeFailed");
        NativeQuicServer.ClassifyAcceptFailure(new System.Security.Authentication.AuthenticationException("tls"))
            .ShouldBe("HandshakeFailed");
        NativeQuicServer.ClassifyAcceptFailure(new InvalidOperationException("unexpected"))
            .ShouldBe("Error");
    }

    [Fact]
    public void Limits_OutOfRange_AreRefused()
    {
        using var serverCert = SelfSignedCertificate.Generate("CN=limits-range");

        Should.Throw<ArgumentOutOfRangeException>(() => new NativeQuicServer(
            serverCert, new MachineId(1u), "SERVER", limits: new NativeQuicServerLimits(TimeSpan.Zero, 1)));
        Should.Throw<ArgumentOutOfRangeException>(() => new NativeQuicServer(
            serverCert, new MachineId(1u), "SERVER", limits: new NativeQuicServerLimits(TimeSpan.FromSeconds(1), 0)));
    }

    private static IReadOnlyList<CapturedLogEntry> Rejections(DiagnosticLogCapture log) =>
        log.WithId(KvmLogEvents.NativeInboundRejected.Id);

    private static async Task<NativeQuicServer> StartServerAsync(
        X509Certificate2 serverCert,
        ILogger log,
        PeerCertificateStore? pinnedPeers = null,
        Func<IPAddress, bool>? inboundValidator = null,
        NativeQuicServerLimits? limits = null)
    {
        var server = new NativeQuicServer(
            serverCert, new MachineId(0x1u), "SERVER",
            new IPEndPoint(IPAddress.Loopback, 0),
            log,
            pinnedPeers: pinnedPeers,
            inboundValidator: inboundValidator,
            limits: limits);
        await server.StartAsync();
        return server;
    }

    // A real client must still get a session.
    private static async Task ExpectServedAsync(NativeQuicServer server, X509Certificate2 clientCert)
    {
        using var cts = new CancellationTokenSource(Patience);
        var accept = server.AcceptedPeers.ReadAsync(cts.Token).AsTask();
        await using var clientPeer = await NativeQuicClient.ConnectAsync(
            server.LocalEndPoint!, clientCert, new MachineId(0x2u), "CLIENT", ct: cts.Token);
        await using var serverPeer = await accept;

        clientPeer.Id.ShouldBe(new MachineId(0x1u));
        serverPeer.Id.ShouldBe(new MachineId(0x2u));
    }

    // The server never opens a stream, so waiting for one ends only when it
    // closes the connection.
    private static async Task ExpectClosedByTheServerAsync(QuicConnection client)
    {
        using var cts = new CancellationTokenSource(Patience);
        await Should.ThrowAsync<QuicException>(async () => await client.AcceptInboundStreamAsync(cts.Token));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            waited.Elapsed.ShouldBeLessThan(Patience, "the condition did not become true");
            await Task.Delay(20);
        }
    }

    /// <summary>A QUIC client that speaks no otak-kvm: it sends only what the test writes.</summary>
    internal static async Task<QuicConnection> ConnectRawAsync(
        IPEndPoint server,
        Action? onServerCertificate = null,
        bool acceptServerCertificate = true,
        CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Patience);
        return await QuicConnection.ConnectAsync(
            new QuicClientConnectionOptions
            {
                RemoteEndPoint = server,
                MaxInboundBidirectionalStreams = 1,   // lets the test wait for one (see ExpectClosedByTheServerAsync)
                DefaultStreamErrorCode = 0x0A,
                DefaultCloseErrorCode = 0x0B,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    ApplicationProtocols = NativeQuicConstants.AlpnProtocols(),
                    RemoteCertificateValidationCallback = (_, _, _, _) =>
                    {
                        onServerCertificate?.Invoke();
                        return acceptServerCertificate;
                    },
                },
            },
            deadline.Token);
    }

    internal static byte[] LengthPrefix(uint length)
    {
        var prefix = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(prefix, length);
        return prefix;
    }
}
