#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Diagnostics;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Pairing;
using OtakKvm.Transport.Native.Quic;

namespace OtakKvm.Transport.Native.Tests;

/// <summary>
/// #27: a native session needs a current pairing. An open invitation lets
/// an unknown certificate reach the pairing handler but never makes it a
/// session, a hello must name the machine its certificate was paired as,
/// and removing a pairing ends the sessions it authenticated, on either
/// side.
/// </summary>
public sealed class NativeQuicPairingAuthorizationTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    // Pairing runs SPAKE2 over a 2048-bit group on both machines, which on a
    // loaded 2-core CI runner has taken about as long as Patience (#60). The
    // tests here are about authorization, not speed: a pairing gets this
    // deadline for its exchange and no tighter one from the test, so a slow
    // run still pairs and a hung one fails with the deadline's TimeoutException.
    private static readonly TimeSpan PairingDeadline = TimeSpan.FromSeconds(60);

    private static readonly MachineId ServerId = new(0x1u);
    private static readonly MachineId ClientId = new(0x2u);

    [Fact]
    public async Task UnpairedClient_DuringAnInvitation_GetsNoSession_AndCanStillPair()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=authz-invite-server");
        using var clientCert = SelfSignedCertificate.Generate("CN=authz-invite-client");
        var serverStore = NewStore();
        var clientStore = NewStore();
        var pairing = new PairingService();
        var invitation = pairing.CreateInvitation("SERVER");
        var log = new DiagnosticLogCapture();
        await using var server = await StartServerAsync(serverCert, serverStore, log, pairing);

        await ExpectRefusedByTheServerAsync(server, clientCert, ClientId);

        var rejection = Rejections(log).ShouldHaveSingleItem();
        rejection.Prop<string>("Reason").ShouldBe("NotPaired");
        rejection.Level.ShouldBe(LogLevel.Warning);
        server.AcceptedPeers.TryRead(out _).ShouldBeFalse();
        pairing.AttemptsLeft.ShouldBe(PairingService.MaxAttempts, "a refused hello costs the invitation no attempt");

        var outcome = await NativeQuicClient.PairAsync(
            server.LocalEndPoint!, clientCert, ClientId, "CLIENT", invitation.Pin, clientStore,
            handshakeTimeout: PairingDeadline);
        outcome.Paired.ShouldBeTrue();
        await ExpectServedAsync(server, clientCert, clientStore);
    }

    [Fact]
    public async Task HelloNamingAnotherMachine_IsRefused_AndThePairedMachineIsServed()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=authz-identity-server");
        using var clientCert = SelfSignedCertificate.Generate("CN=authz-identity-client");
        var store = NewStore();
        store.Upsert(Paired(ClientId, clientCert));
        var log = new DiagnosticLogCapture();
        await using var server = await StartServerAsync(serverCert, store, log);

        await ExpectRefusedByTheServerAsync(server, clientCert, new MachineId(0x3u));

        var rejection = Rejections(log).ShouldHaveSingleItem();
        rejection.Prop<string>("Reason").ShouldBe("IdentityMismatch");
        rejection.Level.ShouldBe(LogLevel.Warning);
        server.AcceptedPeers.TryRead(out _).ShouldBeFalse();
        await ExpectServedAsync(server, clientCert);
    }

    [Fact]
    public async Task ClientWithoutACertificate_IsNotPaired()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=authz-nocert-server");
        using var pairedCert = SelfSignedCertificate.Generate("CN=authz-nocert-paired");
        var store = NewStore();
        store.Upsert(Paired(ClientId, pairedCert));
        var log = new DiagnosticLogCapture();
        await using var server = await StartServerAsync(serverCert, store, log);

        using (var attempt = new CancellationTokenSource(Patience))
        {
            await Should.ThrowAsync<Exception>(async () =>
            {
                await using var noCertificate = await NativeQuicServerLimitsTests.ConnectRawAsync(
                    server.LocalEndPoint!, ct: attempt.Token);
                await noCertificate.AcceptInboundStreamAsync(attempt.Token);   // ends when the server closes
            });
        }

        await WaitUntilAsync(() => Rejections(log).Any(r => r.Prop<string>("Reason") == "NotPaired"));
        var notPaired = Rejections(log).Single(r => r.Prop<string>("Reason") == "NotPaired");
        notPaired.Level.ShouldBe(LogLevel.Warning);
        notPaired.Prop<string?>("Endpoint").ShouldNotBeNullOrEmpty();
        await ExpectServedAsync(server, pairedCert);
    }

    [Fact]
    public async Task RemovingThePairing_EndsTheInboundSession()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=authz-unpin-in-server");
        using var clientCert = SelfSignedCertificate.Generate("CN=authz-unpin-in-client");
        var store = NewStore();
        store.Upsert(Paired(ClientId, clientCert));
        var log = new DiagnosticLogCapture();
        await using var server = await StartServerAsync(serverCert, store, log);
        using var cts = new CancellationTokenSource(Patience);
        var accept = server.AcceptedPeers.ReadAsync(cts.Token).AsTask();
        await using var clientPeer = await NativeQuicClient.ConnectAsync(
            server.LocalEndPoint!, clientCert, ClientId, "CLIENT", ct: cts.Token);
        var serverPeer = await accept;

        try
        {
            serverPeer.State.ShouldBe(PeerState.Connected);
            store.Remove(PeerCertificateStore.ComputeFingerprint(clientCert)).ShouldBeTrue();

            await serverPeer.Incoming.Completion.WaitAsync(Patience);
            serverPeer.State.ShouldBe(PeerState.Lost);
            var ended = log.WithId(KvmLogEvents.PumpEnded.Id).Single(e => e.Prop<string>("Reason") == "PairingRemoved");
            ended.Level.ShouldBe(LogLevel.Information);
            log.WithId(KvmLogEvents.PumpFailed.Id).ShouldBeEmpty();
        }
        finally
        {
            await serverPeer.DisposeAsync();   // what the bridge does when Incoming completes
        }

        await clientPeer.Incoming.Completion.WaitAsync(Patience);   // the other side learns of it
    }

    [Fact]
    public async Task RemovingThePairing_EndsTheOutboundSession()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=authz-unpin-out-server");
        using var clientCert = SelfSignedCertificate.Generate("CN=authz-unpin-out-client");
        var clientStore = NewStore();
        clientStore.Upsert(Paired(ServerId, serverCert));
        await using var server = await StartServerAsync(serverCert, pinnedPeers: null, NullLogger.Instance);
        var log = new DiagnosticLogCapture();
        using var cts = new CancellationTokenSource(Patience);
        var accept = server.AcceptedPeers.ReadAsync(cts.Token).AsTask();
        await using var clientPeer = await NativeQuicClient.ConnectAsync(
            server.LocalEndPoint!, clientCert, ClientId, "CLIENT", log, cts.Token, pinnedPeers: clientStore);
        await using var serverPeer = await accept;

        clientStore.Remove(PeerCertificateStore.ComputeFingerprint(serverCert)).ShouldBeTrue();

        await clientPeer.Incoming.Completion.WaitAsync(Patience);
        clientPeer.State.ShouldBe(PeerState.Lost);
        var ended = log.WithId(KvmLogEvents.PumpEnded.Id).Single(e => e.Prop<string>("Reason") == "PairingRemoved");
        ended.Level.ShouldBe(LogLevel.Information);
        log.WithId(KvmLogEvents.PumpFailed.Id).ShouldBeEmpty();
    }

    // A session that already ended for its own reason keeps that reason:
    // removing its pairing before the bridge disposes it says nothing more.
    [Fact]
    public async Task RemovingThePairing_OfASessionThatAlreadyEnded_LogsNoSecondReason()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=authz-unpin-ended-server");
        using var clientCert = SelfSignedCertificate.Generate("CN=authz-unpin-ended-client");
        var store = NewStore();
        store.Upsert(Paired(ClientId, clientCert));
        var log = new DiagnosticLogCapture();
        await using var server = await StartServerAsync(serverCert, store, log);
        using var cts = new CancellationTokenSource(Patience);
        var accept = server.AcceptedPeers.ReadAsync(cts.Token).AsTask();
        var clientPeer = await NativeQuicClient.ConnectAsync(
            server.LocalEndPoint!, clientCert, ClientId, "CLIENT", ct: cts.Token);
        await using var serverPeer = await accept;

        await clientPeer.DisposeAsync();
        await serverPeer.Incoming.Completion.WaitAsync(Patience);
        store.Remove(PeerCertificateStore.ComputeFingerprint(clientCert)).ShouldBeTrue();

        log.WithId(KvmLogEvents.PumpEnded.Id).ShouldNotContain(e => e.Prop<string>("Reason") == "PairingRemoved");
    }

    [Fact]
    public async Task PinnedServer_SayingItIsAnotherMachine_IsRefusedByTheClient()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();
        using var serverCert = SelfSignedCertificate.Generate("CN=authz-client-identity-server");
        using var clientCert = SelfSignedCertificate.Generate("CN=authz-client-identity-client");
        var clientStore = NewStore();
        clientStore.Upsert(Paired(new MachineId(0x9u), serverCert));
        await using var server = await StartServerAsync(serverCert, pinnedPeers: null, NullLogger.Instance);
        using var cts = new CancellationTokenSource(Patience);
        var accept = server.AcceptedPeers.ReadAsync(cts.Token).AsTask();

        var ex = await Should.ThrowAsync<AuthenticationException>(async () =>
            await NativeQuicClient.ConnectAsync(
                server.LocalEndPoint!, clientCert, ClientId, "CLIENT", ct: cts.Token, pinnedPeers: clientStore));

        ex.Message.ShouldContain("another machine");
        await using var serverPeer = await accept;   // the server, with no store, did answer
    }

    private static PeerCertificateStore NewStore() =>
        new(Path.Combine(Path.GetTempPath(), $"authz-{Guid.NewGuid():N}.json"));

    private static PairedPeer Paired(MachineId id, X509Certificate2 certificate) =>
        new(id.Value, $"peer-{id.Value}", PeerCertificateStore.ComputeFingerprint(certificate), PairedAtUnixSeconds: 0);

    private static IReadOnlyList<CapturedLogEntry> Rejections(DiagnosticLogCapture log) =>
        log.WithId(KvmLogEvents.NativeInboundRejected.Id);

    private static async Task<NativeQuicServer> StartServerAsync(
        X509Certificate2 serverCert, PeerCertificateStore? pinnedPeers, ILogger log, PairingService? pairing = null)
    {
        var server = new NativeQuicServer(
            serverCert, ServerId, "SERVER",
            new IPEndPoint(IPAddress.Loopback, 0),
            log,
            pinnedPeers: pinnedPeers,
            pairing: pairing);
        await server.StartAsync();
        return server;
    }

    // The server closes the connection at the hello: the client neither
    // gets a session nor waits for its own deadline.
    private static async Task ExpectRefusedByTheServerAsync(
        NativeQuicServer server, X509Certificate2 clientCert, MachineId selfId)
    {
        using var attempt = new CancellationTokenSource(Patience);
        var refused = await Should.ThrowAsync<Exception>(async () =>
            await NativeQuicClient.ConnectAsync(server.LocalEndPoint!, clientCert, selfId, "CLIENT", ct: attempt.Token));
        (refused is OperationCanceledException or TimeoutException).ShouldBeFalse(refused.GetType().Name);
    }

    private static async Task ExpectServedAsync(
        NativeQuicServer server, X509Certificate2 clientCert, PeerCertificateStore? clientStore = null)
    {
        using var cts = new CancellationTokenSource(Patience);
        var accept = server.AcceptedPeers.ReadAsync(cts.Token).AsTask();
        await using var clientPeer = await NativeQuicClient.ConnectAsync(
            server.LocalEndPoint!, clientCert, ClientId, "CLIENT", ct: cts.Token, pinnedPeers: clientStore);
        await using var serverPeer = await accept;

        clientPeer.Id.ShouldBe(ServerId);
        serverPeer.Id.ShouldBe(ClientId);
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
}
