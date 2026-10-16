#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Net;
using System.Net.Quic;
using System.Security.Cryptography.X509Certificates;
using OtakKvm.Core;
using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Pairing;
using OtakKvm.Transport.Native.Quic;
using OtakKvm.Transport.Native.Session;

namespace OtakKvm.Transport.Native.Tests;

/// <summary>
/// #29 over real QUIC on loopback: the persisted identity keeps a pairing
/// across restarts, keep-alive holds an idle session open, and a joiner's
/// reconnector finds the inviter again after the inviter restarts.
/// </summary>
public class NativeReconnectLoopbackTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private static readonly MachineId InviterId = new(0x1111u);
    private static readonly MachineId JoinerId = new(0x2222u);
    private static readonly MachineId OtherId = new(0x3333u);

    private static readonly NativeReconnectorOptions FastRetry = new()
    {
        InitialDelay = TimeSpan.FromMilliseconds(50),
        MaxDelay = TimeSpan.FromMilliseconds(400),
        Random = () => 0.5,
    };

    [Fact]
    public async Task NativeIdentity_KeepsItsKeyAcrossLoads_AndMsQuicServesIt()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        var serverKey = TestKeyName("server");
        var clientKey = TestKeyName("client");
        try
        {
            NativeIdentity.Exists(serverKey).ShouldBeFalse();
            string firstFingerprint;
            using (var first = NativeIdentity.LoadOrCreate(serverKey))
            {
                firstFingerprint = PeerCertificateStore.ComputeFingerprint(first);
            }

            NativeIdentity.Exists(serverKey).ShouldBeTrue();
            using var serverCert = NativeIdentity.LoadOrCreate(serverKey);
            using var clientCert = NativeIdentity.LoadOrCreate(clientKey);
            PeerCertificateStore.ComputeFingerprint(serverCert).ShouldBe(firstFingerprint, "a reload keeps the key, so the pin");
            PeerCertificateStore.ComputeFingerprint(clientCert).ShouldNotBe(firstFingerprint);
            serverCert.HasPrivateKey.ShouldBeTrue();
            using (var key = serverCert.GetRSAPrivateKey()!)
            {
                Should.Throw<System.Security.Cryptography.CryptographicException>(
                    () => key.ExportParameters(includePrivateParameters: true), "the key never leaves the store");
            }

            var serverStore = NewStore();
            var clientStore = NewStore();
            try
            {
                serverStore.Upsert(new PairedPeer(JoinerId.Value, "JOINER", PeerCertificateStore.ComputeFingerprint(clientCert), 0));
                clientStore.Upsert(new PairedPeer(InviterId.Value, "INVITER", firstFingerprint, 0));
                await using var server = await StartServerAsync(serverCert, serverStore, 0);

                using var cts = new CancellationTokenSource(Patience);
                await using var client = await NativeQuicClient.ConnectAsync(
                    Loopback(server.LocalEndPoint!.Port), clientCert, JoinerId, "JOINER",
                    ct: cts.Token, pinnedPeers: clientStore, expectedFingerprint: firstFingerprint);
                await using var accepted = await server.AcceptedPeers.ReadAsync(cts.Token);

                client.Id.ShouldBe(InviterId);
                accepted.Id.ShouldBe(JoinerId);
            }
            finally
            {
                DeleteStore(serverStore);
                DeleteStore(clientStore);
            }
        }
        finally
        {
            NativeIdentity.Delete(serverKey);
            NativeIdentity.Delete(clientKey);
        }

        NativeIdentity.Exists(serverKey).ShouldBeFalse();
        NativeIdentity.Delete(serverKey).ShouldBeFalse("nothing left to delete");
    }

    [Fact]
    public void Liveness_DefaultsAndRefusesValuesQuicCannotUse()
    {
        NativeQuicLiveness.Resolve(null).ShouldBe(NativeQuicLiveness.Default);
        NativeQuicLiveness.Default.KeepAliveInterval.ShouldBe(TimeSpan.FromSeconds(5));
        NativeQuicLiveness.Default.IdleTimeout.ShouldBe(TimeSpan.FromSeconds(15));
        NativeQuicLiveness.Resolve(new(Timeout.InfiniteTimeSpan, TimeSpan.FromSeconds(1)))
            .KeepAliveInterval.ShouldBe(Timeout.InfiniteTimeSpan);

        Should.Throw<ArgumentOutOfRangeException>(() => NativeQuicLiveness.Resolve(new(TimeSpan.Zero, TimeSpan.FromSeconds(1))));
        Should.Throw<ArgumentOutOfRangeException>(() => NativeQuicLiveness.Resolve(new(TimeSpan.FromSeconds(-2), TimeSpan.FromSeconds(1))));
        Should.Throw<ArgumentOutOfRangeException>(() => NativeQuicLiveness.Resolve(new(TimeSpan.FromSeconds(1), TimeSpan.Zero)));
        Should.Throw<ArgumentOutOfRangeException>(() => NativeQuicLiveness.Resolve(new(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan)));
    }

    [Theory]
    [InlineData(true, false, true)]    // the server's PINGs alone hold it open
    [InlineData(false, true, true)]    // the client's PINGs alone hold it open
    [InlineData(false, false, false)]  // without PINGs the idle timeout closes it
    public async Task IdleSession_StaysOpenOnlyWithKeepAlive(bool serverPings, bool clientPings, bool staysOpen)
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        var idle = TimeSpan.FromMilliseconds(1500);
        NativeQuicLiveness Side(bool pings) =>
            new(pings ? TimeSpan.FromMilliseconds(300) : Timeout.InfiniteTimeSpan, idle);

        using var serverCert = SelfSignedCertificate.Generate("CN=liveness-server");
        using var clientCert = SelfSignedCertificate.Generate("CN=liveness-client");
        var serverStore = NewStore();
        try
        {
            serverStore.Upsert(new PairedPeer(JoinerId.Value, "JOINER", PeerCertificateStore.ComputeFingerprint(clientCert), 0));
            await using var server = await StartServerAsync(serverCert, serverStore, 0, Side(serverPings));

            using var cts = new CancellationTokenSource(Patience);
            await using var client = await ConnectUnlessTheIdleTimeoutClosesItAsync(
                server, clientCert, Side(clientPings), closesWhenSilent: !staysOpen, cts.Token);
            if (client is null)
            {
                return;
            }

            await using var accepted = await server.AcceptedPeers.ReadAsync(cts.Token);

            // Three idle timeouts with no input event either way.
            await Task.Delay(idle * 3);

            if (!staysOpen)
            {
                // Each side notices the close on a pool thread, which a
                // loaded runner can hold back past the delay above (#60).
                await client.Incoming.Completion.WaitAsync(Patience);
                await accepted.Incoming.Completion.WaitAsync(Patience);
            }
            else
            {
                client.Incoming.Completion.IsCompleted.ShouldBeFalse();
                accepted.Incoming.Completion.IsCompleted.ShouldBeFalse();
            }
        }
        finally
        {
            DeleteStore(serverStore);
        }
    }

    // Without PINGs nothing crosses the connection while the server answers
    // the hello, and a loaded runner can hold that answer back for longer
    // than the idle timeout (#60). The idle timeout then closes the
    // connection before it becomes a session: null, for that case only.
    // With PINGs on either side the hello must get through.
    private static async Task<QuicPeer?> ConnectUnlessTheIdleTimeoutClosesItAsync(
        NativeQuicServer server, X509Certificate2 clientCert, NativeQuicLiveness liveness,
        bool closesWhenSilent, CancellationToken ct)
    {
        try
        {
            return await NativeQuicClient.ConnectAsync(
                Loopback(server.LocalEndPoint!.Port), clientCert, JoinerId, "JOINER",
                ct: ct, liveness: liveness);
        }
        catch (QuicException silent) when (closesWhenSilent && silent.QuicError == QuicError.ConnectionIdle)
        {
            return null;
        }
    }

    [Fact]
    public async Task ConnectAsync_RefusesAPinnedServerThatIsNotTheExpectedOne()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var otherCert = SelfSignedCertificate.Generate("CN=other-paired");
        using var expectedCert = SelfSignedCertificate.Generate("CN=expected-paired");
        using var clientCert = SelfSignedCertificate.Generate("CN=dialler");
        var serverStore = NewStore();
        var clientStore = NewStore();
        try
        {
            serverStore.Upsert(new PairedPeer(JoinerId.Value, "JOINER", PeerCertificateStore.ComputeFingerprint(clientCert), 0));
            clientStore.Upsert(new PairedPeer(OtherId.Value, "OTHER", PeerCertificateStore.ComputeFingerprint(otherCert), 0));
            clientStore.Upsert(new PairedPeer(InviterId.Value, "EXPECTED", PeerCertificateStore.ComputeFingerprint(expectedCert), 0));

            // The other paired machine now answers at the address.
            await using var server = await StartServerAsync(otherCert, serverStore, 0, id: OtherId);
            using var cts = new CancellationTokenSource(Patience);

            await Should.ThrowAsync<Exception>(async () =>
            {
                await using var _ = await NativeQuicClient.ConnectAsync(
                    Loopback(server.LocalEndPoint!.Port), clientCert, JoinerId, "JOINER",
                    ct: cts.Token, pinnedPeers: clientStore,
                    expectedFingerprint: PeerCertificateStore.ComputeFingerprint(expectedCert));
            });

            // The same dial without the expectation is accepted: the refusal is the expectation's.
            await using var accepted = await NativeQuicClient.ConnectAsync(
                Loopback(server.LocalEndPoint!.Port), clientCert, JoinerId, "JOINER",
                ct: cts.Token, pinnedPeers: clientStore);
            accepted.Id.ShouldBe(OtherId);
        }
        finally
        {
            DeleteStore(serverStore);
            DeleteStore(clientStore);
        }
    }

    [Fact]
    public async Task Reconnector_FindsTheInviterAgain_AfterItRestarts()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var inviterCert = SelfSignedCertificate.Generate("CN=restart-inviter");
        using var joinerCert = SelfSignedCertificate.Generate("CN=restart-joiner");
        var inviterStore = NewStore();
        var joinerStore = NewStore();
        try
        {
            inviterStore.Upsert(new PairedPeer(JoinerId.Value, "JOINER", PeerCertificateStore.ComputeFingerprint(joinerCert), 0));
            var server = await StartServerAsync(inviterCert, inviterStore, 0);
            var port = server.LocalEndPoint!.Port;
            joinerStore.Upsert(new PairedPeer(
                InviterId.Value, "INVITER", PeerCertificateStore.ComputeFingerprint(inviterCert), 0, $"127.0.0.1:{port}"));

            var handedOver = System.Threading.Channels.Channel.CreateUnbounded<IPeer>();
            await using var set = NewJoinerSet(joinerCert, joinerStore, handedOver.Writer);
            await set.SyncAsync(joinerStore.Snapshot());

            using var cts = new CancellationTokenSource(Patience);
            var firstOutbound = await handedOver.Reader.ReadAsync(cts.Token);
            await using (var firstInbound = await server.AcceptedPeers.ReadAsync(cts.Token))
            {
                firstOutbound.Id.ShouldBe(InviterId);
                firstInbound.Id.ShouldBe(JoinerId);

                // A restart drops the listener and its sessions together. Closing
                // the session first lets the joiner redial the old listener, and
                // the test would then be about that session instead.
                await server.DisposeAsync();
            }

            await firstOutbound.Incoming.Completion.WaitAsync(cts.Token);

            await using var restarted = await StartServerAsync(inviterCert, inviterStore, port);
            var secondInbound = await restarted.AcceptedPeers.ReadAsync(cts.Token);
            await using (secondInbound)
            {
                secondInbound.Id.ShouldBe(JoinerId);
                var secondOutbound = await handedOver.Reader.ReadAsync(cts.Token);
                secondOutbound.ShouldNotBeSameAs(firstOutbound);
                secondOutbound.Id.ShouldBe(InviterId);
            }
        }
        finally
        {
            DeleteStore(inviterStore);
            DeleteStore(joinerStore);
        }
    }

    [Fact]
    public async Task FullRestart_ReloadsIdentitiesAndPinsFromDisk_AndReconnectsWithoutPairingAgain()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        var inviterKey = TestKeyName("inviter");
        var joinerKey = TestKeyName("joiner");
        var inviterPath = NewStorePath();
        var joinerPath = NewStorePath();
        try
        {
            int port;

            // ---- Before the restart: pair over the invitation code.
            using (var inviterCert = NativeIdentity.LoadOrCreate(inviterKey))
            using (var joinerCert = NativeIdentity.LoadOrCreate(joinerKey))
            {
                var inviterStore = new PeerCertificateStore(inviterPath);
                var joinerStore = new PeerCertificateStore(joinerPath);
                var pairing = new PairingService();
                var invitation = pairing.CreateInvitation("INVITER");
                await using var server = new NativeQuicServer(
                    inviterCert, InviterId, "INVITER", new IPEndPoint(IPAddress.Loopback, 0),
                    pinnedPeers: inviterStore, pairing: pairing);
                await server.StartAsync();
                port = server.LocalEndPoint!.Port;

                using var cts = new CancellationTokenSource(Patience);
                var outcome = await NativeQuicClient.PairAsync(
                    Loopback(port), joinerCert, JoinerId, "JOINER", invitation.Pin, joinerStore, cts.Token);
                outcome.Paired.ShouldBeTrue(outcome.Reason);
            }

            // ---- After the restart: everything comes back from disk.
            using var inviterAgain = NativeIdentity.LoadOrCreate(inviterKey);
            using var joinerAgain = NativeIdentity.LoadOrCreate(joinerKey);
            var inviterReloaded = new PeerCertificateStore(inviterPath);
            var joinerReloaded = new PeerCertificateStore(joinerPath);
            (await inviterReloaded.LoadAsync()).ShouldBeNull();
            (await joinerReloaded.LoadAsync()).ShouldBeNull();

            var pin = joinerReloaded.Snapshot().ShouldHaveSingleItem();
            pin.FingerprintHex.ShouldBe(PeerCertificateStore.ComputeFingerprint(inviterAgain));
            pin.DialEndpoint.ShouldBe($"127.0.0.1:{port}", "the joiner remembers where it dialled");
            inviterReloaded.Snapshot().ShouldHaveSingleItem().DialEndpoint.ShouldBeNull("the inviter waits to be dialled");

            await using var restarted = await StartServerAsync(inviterAgain, inviterReloaded, port);
            var handedOver = System.Threading.Channels.Channel.CreateUnbounded<IPeer>();
            await using var set = NewJoinerSet(joinerAgain, joinerReloaded, handedOver.Writer);
            await set.SyncAsync(joinerReloaded.Snapshot());

            using var wait = new CancellationTokenSource(Patience);
            await using var inbound = await restarted.AcceptedPeers.ReadAsync(wait.Token);
            inbound.Id.ShouldBe(JoinerId);
            (await handedOver.Reader.ReadAsync(wait.Token)).Id.ShouldBe(InviterId);
        }
        finally
        {
            NativeIdentity.Delete(inviterKey);
            NativeIdentity.Delete(joinerKey);
            DeleteFile(inviterPath);
            DeleteFile(joinerPath);
        }
    }

    private static NativeReconnectorSet NewJoinerSet(
        X509Certificate2 joinerCert, PeerCertificateStore joinerStore,
        System.Threading.Channels.ChannelWriter<IPeer> handedOver) =>
        new(
            async (pin, endpoint, ct) => await NativeQuicClient.ConnectAsync(
                endpoint, joinerCert, JoinerId, "JOINER", ct: ct,
                pinnedPeers: joinerStore, expectedFingerprint: pin.FingerprintHex,
                liveness: new(TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(2))),
            (peer, _) =>
            {
                handedOver.TryWrite(peer);
                return Task.CompletedTask;
            },
            options: FastRetry);

    private static async Task<NativeQuicServer> StartServerAsync(
        X509Certificate2 cert, PeerCertificateStore store, int port, NativeQuicLiveness? liveness = null,
        MachineId? id = null)
    {
        var server = new NativeQuicServer(
            cert, id ?? InviterId, "INVITER", new IPEndPoint(IPAddress.Loopback, port),
            pinnedPeers: store, liveness: liveness);
        await server.StartAsync();
        return server;
    }

    private static IPEndPoint Loopback(int port) => new(IPAddress.Loopback, port);

    private static string TestKeyName(string role) => $"otak-kvm-test-{role}-{Guid.NewGuid():N}";

    private static string NewStorePath() => Path.Combine(Path.GetTempPath(), $"reconnect-{Guid.NewGuid():N}.json");

    private static PeerCertificateStore NewStore() => new(NewStorePath());

    private static void DeleteStore(PeerCertificateStore store) => DeleteFile(store.FilePath);

    private static void DeleteFile(string path)
    {
        File.Delete(path);
        File.Delete(path + ".bak");
    }
}
