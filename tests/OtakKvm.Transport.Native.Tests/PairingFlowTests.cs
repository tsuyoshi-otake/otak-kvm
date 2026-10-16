#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Native.Codec;
using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Pairing;
using OtakKvm.Transport.Native.Quic;

namespace OtakKvm.Transport.Native.Tests;

/// <summary>
/// #28: pairing over QUIC is a SPAKE2 run over the invitation code. The code
/// never crosses the wire, a relay in the middle gets nothing pinned, every
/// request costs the invitation one of its attempts, and the last allowed
/// failure closes it. Each pairing logs 1038 NativePairing without the code.
/// </summary>
public class PairingFlowTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    // A pairing runs SPAKE2 over a 2048-bit group on both machines, which on
    // a loaded 2-core CI runner has taken about 10 s (#60). The tests here
    // are about what a pairing grants, not how fast it is: each pairing gets
    // this deadline (PairAsync's handshakeTimeout, a raw joiner's patience)
    // and no tighter token from the test (#62), so a slow run still pairs and
    // a hung one still fails. Patience is for the waits that run no SPAKE2.
    private static readonly TimeSpan PairingDeadline = TimeSpan.FromSeconds(60);
    private static readonly MachineId InviterId = new(0x1111u);
    private static readonly MachineId JoinerId = new(0x2222u);

    [Fact]
    public async Task PairAsync_ValidPin_BothSidesPersistFingerprint()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var serverCert = SelfSignedCertificate.Generate("CN=inviter");
        using var clientCert = SelfSignedCertificate.Generate("CN=joiner");
        var serverStore = NewStore("server");
        var clientStore = NewStore("client");
        var pairing = new PairingService();
        var invitation = pairing.CreateInvitation("INVITER");
        var log = new DiagnosticLogCapture();
        await using var server = await StartInviterAsync(serverCert, serverStore, pairing, log);

        var outcome = await NativeQuicClient.PairAsync(
            Loopback(server), clientCert, JoinerId, "JOINER", invitation.Pin, clientStore,
            handshakeTimeout: PairingDeadline);

        outcome.Paired.ShouldBeTrue(outcome.Reason);
        outcome.RemoteName.ShouldBe("INVITER");
        outcome.Reason.ShouldBe(PairingReasons.Paired);
        clientStore.TryGet(PeerCertificateStore.ComputeFingerprint(serverCert), out var inviter).ShouldBeTrue();
        inviter!.Id.ShouldBe(InviterId.Value);
        inviter.Name.ShouldBe("INVITER");
        serverStore.TryGet(PeerCertificateStore.ComputeFingerprint(clientCert), out var joiner).ShouldBeTrue();
        joiner!.Id.ShouldBe(JoinerId.Value);
        joiner.Name.ShouldBe("JOINER");
        pairing.OpenInvitation.ShouldBeNull("the invitation was consumed");

        var paired = Pairings(log).ShouldHaveSingleItem();
        paired.Level.ShouldBe(LogLevel.Information);
        paired.Prop<string>("Outcome").ShouldBe("Paired");
        paired.Prop<MachineId>("PeerId").ShouldBe(JoinerId);
        paired.Prop<string>("Name").ShouldBe("JOINER");
        paired.Prop<string>("Endpoint").ShouldNotBeNullOrEmpty();
        ShouldNotLeak(log, invitation.Pin, serverCert, clientCert);
    }

    [Fact]
    public async Task PairAsync_WrongPin_FailsWithoutConfirming_AndCostsOneAttempt()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var serverCert = SelfSignedCertificate.Generate("CN=inviter-w");
        using var clientCert = SelfSignedCertificate.Generate("CN=joiner-w");
        var serverStore = NewStore("server");
        var clientStore = NewStore("client");
        var pairing = new PairingService();
        var invitation = pairing.CreateInvitation("INVITER");
        var log = new DiagnosticLogCapture();
        await using var server = await StartInviterAsync(serverCert, serverStore, pairing, log);

        var outcome = await NativeQuicClient.PairAsync(
            Loopback(server), clientCert, JoinerId, "JOINER", OtherCode(invitation.Pin), clientStore,
            handshakeTimeout: PairingDeadline);

        outcome.Paired.ShouldBeFalse();
        outcome.Reason.ShouldBe(PairingReasons.CodeMismatch);
        outcome.RemoteName.ShouldBe("INVITER");
        clientStore.Snapshot().ShouldBeEmpty();
        serverStore.Snapshot().ShouldBeEmpty();

        // The joiner closed without confirming; the inviter learns only that.
        var refused = await WaitForPairingAsync(log, "Refused");
        refused.Level.ShouldBe(LogLevel.Warning);
        refused.Prop<string>("Reason").ShouldBe("NotConfirmed");
        refused.Prop<int>("AttemptsLeft").ShouldBe(PairingService.MaxAttempts - 1);
        pairing.OpenInvitation.ShouldBe(invitation);
        pairing.AttemptsLeft.ShouldBe(PairingService.MaxAttempts - 1);
        ShouldNotLeak(log, invitation.Pin, serverCert, clientCert);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PairingResponse_StaysReadable_WhenTheJoinerReadsLate(bool validPin)
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var serverCert = SelfSignedCertificate.Generate("CN=inviter-late");
        using var clientCert = SelfSignedCertificate.Generate("CN=joiner-late");
        var serverStore = NewStore("server");
        var pairing = new PairingService();
        var invitation = pairing.CreateInvitation("INVITER");
        var log = new DiagnosticLogCapture();
        await using var server = await StartInviterAsync(serverCert, serverStore, pairing, log);
        using var cts = new CancellationTokenSource(PairingDeadline);

        // The joiner's side of NativeQuicClient.PairAsync, except that a
        // joiner with the wrong code confirms anyway, and with a pause
        // before it reads the answer.
        await using var joiner = await RawJoiner.ConnectAsync(server, clientCert, cts.Token);
        var spake = Spake2.Start(Spake2Role.Joiner, validPin ? invitation.Pin : OtherCode(invitation.Pin));
        await joiner.SendAsync(Request(spake.Share), cts.Token);
        var challenge = (await joiner.ReadAsync(cts.Token)).ShouldBeOfType<PairingChallengeEvent>();
        challenge.Origin.ShouldBe(InviterId);
        challenge.DisplayName.ShouldBe("INVITER");
        spake.TryFinish(challenge.Share, JoinerParty(clientCert), InviterParty(serverCert), out var confirmation).ShouldBeTrue();
        confirmation.Verify(challenge.Confirmation).ShouldBe(validPin);
        await joiner.SendAsync(Confirm(confirmation.Mine), cts.Token);

        // A joiner on a loaded machine can be scheduled only after the
        // inviter has decided and answered. On acceptance the inviter has
        // already committed to the pairing, so the answer must still arrive.
        while (validPin && pairing.OpenInvitation is not null)
        {
            await Task.Delay(20, cts.Token);
        }
        await Task.Delay(TimeSpan.FromSeconds(1), cts.Token);

        var answer = (await joiner.ReadAsync(cts.Token)).ShouldBeOfType<PairingResponseEvent>();
        answer.Accepted.ShouldBe(validPin, answer.Reason);
        answer.Reason.ShouldBe(validPin ? PairingReasons.Paired : PairingReasons.CodeMismatch);
        serverStore.Contains(PeerCertificateStore.ComputeFingerprint(clientCert)).ShouldBe(validPin);
        if (!validPin)
        {
            var refused = Pairings(log).ShouldHaveSingleItem();
            refused.Prop<string>("Outcome").ShouldBe("Refused");
            refused.Prop<string>("Reason").ShouldBe("ConfirmationMismatch");
        }
    }

    [Fact]
    public async Task RelayInTheMiddle_GetsNothingPinned_AndNeverSeesTheCode()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var serverCert = SelfSignedCertificate.Generate("CN=inviter-relay");
        using var clientCert = SelfSignedCertificate.Generate("CN=joiner-relay");
        using var relayServerCert = SelfSignedCertificate.Generate("CN=relay-as-inviter");
        using var relayClientCert = SelfSignedCertificate.Generate("CN=relay-as-joiner");
        var serverStore = NewStore("server");
        var clientStore = NewStore("client");
        var pairing = new PairingService();
        var invitation = pairing.CreateInvitation("INVITER");
        var log = new DiagnosticLogCapture();
        await using var server = await StartInviterAsync(serverCert, serverStore, pairing, log);
        await using var relay = await TlsRelay.StartAsync(Loopback(server), relayServerCert, relayClientCert);

        // The user typed the right code; the relay forwards every byte as is.
        var outcome = await NativeQuicClient.PairAsync(
            relay.LocalEndPoint, clientCert, JoinerId, "JOINER", invitation.Pin, clientStore,
            handshakeTimeout: PairingDeadline);

        outcome.Paired.ShouldBeFalse();
        outcome.Reason.ShouldBe(PairingReasons.CodeMismatch);
        clientStore.Snapshot().ShouldBeEmpty();
        serverStore.Snapshot().ShouldBeEmpty();
        var refused = await WaitForPairingAsync(log, "Refused");
        refused.Prop<string>("Reason").ShouldBe("NotConfirmed");
        pairing.OpenInvitation.ShouldBe(invitation);
        pairing.AttemptsLeft.ShouldBe(PairingService.MaxAttempts - 1);

        // What the relay saw: a share each way and the inviter's
        // confirmation, never the code; the joiner sent no confirmation.
        var fromJoiner = relay.Recorded(fromJoiner: true);
        var fromInviter = relay.Recorded(fromJoiner: false);
        using (var frames = new MemoryStream(fromJoiner))
        {
            (await NativeEventCodec.DecodeAsync(frames)).ShouldBeOfType<PairingRequestEvent>();
            (await NativeEventCodec.DecodeAsync(frames)).ShouldBeNull();
        }

        using (var frames = new MemoryStream(fromInviter))
        {
            (await NativeEventCodec.DecodeAsync(frames)).ShouldBeOfType<PairingChallengeEvent>();
        }

        foreach (var text in new[] { Encoding.UTF8.GetString(fromJoiner), Encoding.UTF8.GetString(fromInviter) })
        {
            text.ShouldNotContain($"\"{invitation.Pin}\"");
            text.ShouldNotContain("\"pin\"", Case.Insensitive);
        }
    }

    [Fact]
    public async Task LastAllowedWrongPin_ClosesTheInvitation_AndTheRightPinNoLongerPairs()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var serverCert = SelfSignedCertificate.Generate("CN=inviter-guess");
        using var clientCert = SelfSignedCertificate.Generate("CN=joiner-guess");
        var serverStore = NewStore("server");
        var clientStore = NewStore("client");
        var pairing = new PairingService();
        var invitation = pairing.CreateInvitation("INVITER");
        var log = new DiagnosticLogCapture();
        await using var server = await StartInviterAsync(serverCert, serverStore, pairing, log);

        // The single Refused line asserted below needs the five refusals to
        // fall within one refusal-log window (the server's 60 s, real time):
        // that window, not a test token, is how slow the attempts may be (#62).
        var attempts = Stopwatch.StartNew();
        for (var attempt = 0; attempt < PairingService.MaxAttempts; attempt++)
        {
            var guess = await NativeQuicClient.PairAsync(
                Loopback(server), clientCert, JoinerId, "JOINER", OtherCode(invitation.Pin, attempt), clientStore,
                handshakeTimeout: PairingDeadline);
            guess.Paired.ShouldBeFalse();
            guess.Reason.ShouldBe(PairingReasons.CodeMismatch);
        }

        attempts.Stop();

        var closed = await WaitForPairingAsync(log, "Closed");
        closed.Level.ShouldBe(LogLevel.Warning);
        closed.Prop<int>("Attempts").ShouldBe(PairingService.MaxAttempts);
        pairing.OpenInvitation.ShouldBeNull();

        // No invitation with attempts left: the unpaired certificate is
        // refused at TLS, before any share is exchanged.
        var refused = await Should.ThrowAsync<Exception>(async () =>
            await NativeQuicClient.PairAsync(
                Loopback(server), clientCert, JoinerId, "JOINER", invitation.Pin, clientStore,
                handshakeTimeout: PairingDeadline));
        refused.ShouldBeOfType<AuthenticationException>(refused.ToString());
        clientStore.Snapshot().ShouldBeEmpty();
        serverStore.Snapshot().ShouldBeEmpty();
        Pairings(log).Count(e => e.Prop<string>("Outcome") == "Closed").ShouldBe(1);
        Pairings(log).Count(e => e.Prop<string>("Outcome") == "Refused").ShouldBe(
            1, $"refusals of one Reason are rate-limited (the five attempts took {attempts.Elapsed.TotalSeconds:0} s of the 60 s window)");
        ShouldNotLeak(log, invitation.Pin, serverCert, clientCert);
    }

    [Fact]
    public async Task AttemptsInProgress_UseUpTheInvitation_AndDroppedJoinersCountAsFailures()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var serverCert = SelfSignedCertificate.Generate("CN=inviter-busy");
        using var clientCert = SelfSignedCertificate.Generate("CN=joiner-busy");
        using var pinnedCert = SelfSignedCertificate.Generate("CN=already-paired");
        var serverStore = NewStore("server");
        var pinnedId = new MachineId(0x5555u);
        serverStore.Upsert(new PairedPeer(pinnedId.Value, "PAIRED", PeerCertificateStore.ComputeFingerprint(pinnedCert), 0));
        var pairing = new PairingService();
        var invitation = pairing.CreateInvitation("INVITER");
        var log = new DiagnosticLogCapture();
        // The holders below keep their attempts for as long as the test
        // waits: the inviter waits as long for each one's confirmation as the
        // test waits in all, five SPAKE2 runs included.
        await using var server = await StartInviterAsync(
            serverCert, serverStore, pairing, log,
            NativeQuicServerLimits.Default with { HandshakeTimeout = PairingDeadline });
        using var cts = new CancellationTokenSource(PairingDeadline);

        // Five joiners that never confirm hold all five attempts.
        var holders = new List<RawJoiner>();
        try
        {
            for (var i = 0; i < PairingService.MaxAttempts; i++)
            {
                var holder = await RawJoiner.ConnectAsync(server, clientCert, cts.Token);
                holders.Add(holder);
                await holder.SendAsync(Request(Spake2.Start(Spake2Role.Joiner, OtherCode(invitation.Pin)).Share), cts.Token);
                (await holder.ReadAsync(cts.Token)).ShouldBeOfType<PairingChallengeEvent>();
            }

            pairing.AttemptsLeft.ShouldBe(0);
            pairing.OpenInvitation.ShouldBe(invitation);

            // Even the right code from an unpaired certificate is refused at TLS.
            await Should.ThrowAsync<Exception>(async () =>
                await NativeQuicClient.PairAsync(
                    Loopback(server), clientCert, JoinerId, "JOINER", invitation.Pin, NewStore("client"),
                    handshakeTimeout: PairingDeadline));

            // A paired certificate passes TLS and is refused by the handler.
            (await PairAsPinnedAsync(server, pinnedCert, pinnedId, invitation.Pin, cts.Token))
                .Reason.ShouldBe(PairingReasons.AttemptsExhausted);
        }
        finally
        {
            foreach (var holder in holders)
            {
                await holder.DisposeAsync();
            }
        }

        var closed = await WaitForPairingAsync(log, "Closed");
        closed.Prop<int>("Attempts").ShouldBe(PairingService.MaxAttempts);
        pairing.OpenInvitation.ShouldBeNull();
        (await PairAsPinnedAsync(server, pinnedCert, pinnedId, invitation.Pin, cts.Token))
            .Reason.ShouldBe(PairingReasons.NoInvitation);
        Pairings(log).Where(e => e.Prop<string>("Outcome") == "Refused").Select(e => e.Prop<string>("Reason"))
            .ShouldBe(["AttemptsExhausted", "NotConfirmed", "NoInvitation"], ignoreOrder: true);
        serverStore.Snapshot().Count.ShouldBe(1);
    }

    [Fact]
    public async Task InvalidShare_IsRefused_AndCostsAnAttempt()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var serverCert = SelfSignedCertificate.Generate("CN=inviter-share");
        using var clientCert = SelfSignedCertificate.Generate("CN=joiner-share");
        var serverStore = NewStore("server");
        var pairing = new PairingService();
        pairing.CreateInvitation("INVITER");
        var log = new DiagnosticLogCapture();
        await using var server = await StartInviterAsync(serverCert, serverStore, pairing, log);
        using var cts = new CancellationTokenSource(PairingDeadline);

        await using var joiner = await RawJoiner.ConnectAsync(server, clientCert, cts.Token);
        await joiner.SendAsync(Request(new byte[Spake2.ElementBytes]), cts.Token);

        var answer = (await joiner.ReadAsync(cts.Token)).ShouldBeOfType<PairingResponseEvent>();
        answer.Accepted.ShouldBeFalse();
        answer.Reason.ShouldBe(PairingReasons.InvalidShare);
        Pairings(log).ShouldHaveSingleItem().Prop<string>("Reason").ShouldBe("InvalidShare");
        pairing.AttemptsLeft.ShouldBe(PairingService.MaxAttempts - 1);
        serverStore.Snapshot().ShouldBeEmpty();
    }

    [Fact]
    public async Task InvitationReplacedDuringTheAttempt_IsRefused_AndNothingIsPinned()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var serverCert = SelfSignedCertificate.Generate("CN=inviter-replaced");
        using var clientCert = SelfSignedCertificate.Generate("CN=joiner-replaced");
        var serverStore = NewStore("server");
        var pairing = new PairingService();
        var invitation = pairing.CreateInvitation("INVITER");
        var log = new DiagnosticLogCapture();
        await using var server = await StartInviterAsync(serverCert, serverStore, pairing, log);
        using var cts = new CancellationTokenSource(PairingDeadline);

        await using var joiner = await RawJoiner.ConnectAsync(server, clientCert, cts.Token);
        var spake = Spake2.Start(Spake2Role.Joiner, invitation.Pin);
        await joiner.SendAsync(Request(spake.Share), cts.Token);
        var challenge = (await joiner.ReadAsync(cts.Token)).ShouldBeOfType<PairingChallengeEvent>();
        spake.TryFinish(challenge.Share, JoinerParty(clientCert), InviterParty(serverCert), out var confirmation).ShouldBeTrue();
        confirmation.Verify(challenge.Confirmation).ShouldBeTrue();

        var replacement = pairing.CreateInvitation("INVITER");
        await joiner.SendAsync(Confirm(confirmation.Mine), cts.Token);

        var answer = (await joiner.ReadAsync(cts.Token)).ShouldBeOfType<PairingResponseEvent>();
        answer.Accepted.ShouldBeFalse();
        answer.Reason.ShouldBe(PairingReasons.InvitationClosed);
        serverStore.Snapshot().ShouldBeEmpty();
        pairing.OpenInvitation.ShouldBe(replacement);
        pairing.AttemptsLeft.ShouldBe(PairingService.MaxAttempts);
        Pairings(log).ShouldHaveSingleItem().Prop<string>("Reason").ShouldBe("InvitationEnded");
    }

    [Fact]
    public async Task PairAsync_ToAHostWithoutPairing_IsRefused()
    {
        QuicTestSupport.SkipUnlessQuicIsAvailable();

        using var serverCert = SelfSignedCertificate.Generate("CN=inviter-off");
        using var clientCert = SelfSignedCertificate.Generate("CN=joiner-off");
        var clientStore = NewStore("client");
        var log = new DiagnosticLogCapture();
        await using var server = await StartInviterAsync(serverCert, store: null, pairing: null, log);

        var outcome = await NativeQuicClient.PairAsync(
            Loopback(server), clientCert, JoinerId, "JOINER", "123456", clientStore,
            handshakeTimeout: PairingDeadline);

        outcome.Paired.ShouldBeFalse();
        outcome.Reason.ShouldBe(PairingReasons.NotEnabled);
        clientStore.Snapshot().ShouldBeEmpty();
        var refused = Pairings(log).ShouldHaveSingleItem();
        refused.Prop<string>("Reason").ShouldBe("NotEnabled");
        refused.Prop<int>("AttemptsLeft").ShouldBe(0);
    }

    private static async Task<PairingResponseEvent> PairAsPinnedAsync(
        NativeQuicServer server, X509Certificate2 pinnedCert, MachineId pinnedId, string code, CancellationToken ct)
    {
        await using var joiner = await RawJoiner.ConnectAsync(server, pinnedCert, ct);
        await joiner.SendAsync(Request(Spake2.Start(Spake2Role.Joiner, code).Share) with { Origin = pinnedId }, ct);
        var answer = (await joiner.ReadAsync(ct)).ShouldBeOfType<PairingResponseEvent>();
        answer.Accepted.ShouldBeFalse();
        return answer;
    }

    private static PeerCertificateStore NewStore(string side) =>
        new(Path.Combine(Path.GetTempPath(), $"pair-{side}-{Guid.NewGuid():N}.json"));

    private static IPEndPoint Loopback(NativeQuicServer server) =>
        new(IPAddress.Loopback, server.LocalEndPoint!.Port);

    private static string OtherCode(string code, int offset = 0)
    {
        var other = (int.Parse(code, System.Globalization.CultureInfo.InvariantCulture) + 1 + offset) % 1_000_000;
        return other.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static PairingParty JoinerParty(X509Certificate2 clientCert) =>
        new(JoinerId, "JOINER", PeerCertificateStore.ComputeFingerprint(clientCert));

    private static PairingParty InviterParty(X509Certificate2 serverCert) =>
        new(InviterId, "INVITER", PeerCertificateStore.ComputeFingerprint(serverCert));

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;

    private static PairingRequestEvent Request(byte[] share) => new()
    {
        Origin = JoinerId,
        Target = MachineId.None,
        TimestampUnixNs = Now(),
        DisplayName = "JOINER",
        Share = share,
    };

    private static PairingConfirmEvent Confirm(byte[] confirmation) => new()
    {
        Origin = JoinerId,
        Target = InviterId,
        TimestampUnixNs = Now(),
        Confirmation = confirmation,
    };

    private static async Task<NativeQuicServer> StartInviterAsync(
        X509Certificate2 cert, PeerCertificateStore? store, PairingService? pairing, ILogger log,
        NativeQuicServerLimits? limits = null)
    {
        var server = new NativeQuicServer(
            cert, InviterId, "INVITER",
            new IPEndPoint(IPAddress.Loopback, 0),
            log,
            pinnedPeers: store,
            pairing: pairing,
            limits: limits);
        await server.StartAsync();
        return server;
    }

    private static IReadOnlyList<CapturedLogEntry> Pairings(DiagnosticLogCapture log) =>
        log.WithId(KvmLogEvents.NativePairing.Id);

    // The inviter ends an attempt after the joiner has closed.
    private static async Task<CapturedLogEntry> WaitForPairingAsync(DiagnosticLogCapture log, string outcome)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var entry = Pairings(log).FirstOrDefault(e => e.Prop<string>("Outcome") == outcome);
            if (entry is not null)
            {
                return entry;
            }

            waited.Elapsed.ShouldBeLessThan(Patience, $"no 1038 {outcome} line");
            await Task.Delay(20);
        }
    }

    // No log line carries the code, and no 1038 line a certificate
    // fingerprint (the Debug lines of the TLS check name the client's).
    private static void ShouldNotLeak(DiagnosticLogCapture log, string code, params X509Certificate2[] certificates)
    {
        foreach (var entry in log.Entries)
        {
            ShouldNotContain(entry, code);
        }

        foreach (var entry in Pairings(log))
        {
            foreach (var fingerprint in certificates.Select(PeerCertificateStore.ComputeFingerprint))
            {
                ShouldNotContain(entry, fingerprint);
            }
        }

        static void ShouldNotContain(CapturedLogEntry entry, string secret)
        {
            entry.Message.ShouldNotContain(secret, Case.Insensitive);
            entry.Properties.Values.ShouldNotContain(
                v => v != null && v.ToString()!.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
    }

    // A joiner driven a message at a time over its own QUIC connection.
    private sealed class RawJoiner : IAsyncDisposable
    {
        private readonly QuicConnection _connection;
        private readonly QuicStream _stream;

        private RawJoiner(QuicConnection connection, QuicStream stream)
        {
            _connection = connection;
            _stream = stream;
        }

        public static async Task<RawJoiner> ConnectAsync(NativeQuicServer server, X509Certificate2 clientCert, CancellationToken ct)
        {
            var connection = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
            {
                RemoteEndPoint = Loopback(server),
                DefaultStreamErrorCode = 0x0A,
                DefaultCloseErrorCode = 0x0B,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    ApplicationProtocols = NativeQuicConstants.AlpnProtocols(),
                    ClientCertificates = new X509CertificateCollection { clientCert },
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                },
            }, ct);
            try
            {
                return new RawJoiner(connection, await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct));
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public async Task SendAsync(InputEvent evt, CancellationToken ct)
        {
            await _stream.WriteAsync(NativeEventCodec.Encode(evt), ct);
            await _stream.FlushAsync(ct);
        }

        public ValueTask<InputEvent?> ReadAsync(CancellationToken ct) => NativeEventCodec.DecodeAsync(_stream, ct);

        public async ValueTask DisposeAsync()
        {
            await _stream.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    // Terminates TLS on both sides with its own certificates and forwards
    // the bytes of one pairing unchanged, keeping a copy of each direction.
    private sealed class TlsRelay : IAsyncDisposable
    {
        private readonly QuicListener _listener;
        private readonly IPEndPoint _inviter;
        private readonly X509Certificate2 _clientCert;
        private readonly CancellationTokenSource _stop = new();
        private readonly MemoryStream _fromJoiner = new();
        private readonly MemoryStream _fromInviter = new();
        private readonly Task _run;

        private TlsRelay(QuicListener listener, IPEndPoint inviter, X509Certificate2 clientCert)
        {
            _listener = listener;
            _inviter = inviter;
            _clientCert = clientCert;
            _run = RelayOneAsync(_stop.Token);
        }

        public IPEndPoint LocalEndPoint => new(IPAddress.Loopback, _listener.LocalEndPoint.Port);

        public static async Task<TlsRelay> StartAsync(IPEndPoint inviter, X509Certificate2 serverCert, X509Certificate2 clientCert)
        {
            var listener = await QuicListener.ListenAsync(new QuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ApplicationProtocols = NativeQuicConstants.AlpnProtocols(),
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
                {
                    DefaultStreamErrorCode = 0x0A,
                    DefaultCloseErrorCode = 0x0B,
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions
                    {
                        ApplicationProtocols = NativeQuicConstants.AlpnProtocols(),
                        ServerCertificate = serverCert,
                        ClientCertificateRequired = true,
                        RemoteCertificateValidationCallback = (_, _, _, _) => true,
                    },
                }),
            });
            return new TlsRelay(listener, inviter, clientCert);
        }

        public byte[] Recorded(bool fromJoiner)
        {
            var record = fromJoiner ? _fromJoiner : _fromInviter;
            lock (record)
            {
                return record.ToArray();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await _run; } catch (Exception) { /* the relay's own failure is not under test */ }
            await _listener.DisposeAsync();
            _stop.Dispose();
        }

        private async Task RelayOneAsync(CancellationToken ct)
        {
            await using var joiner = await _listener.AcceptConnectionAsync(ct);
            await using var joinerStream = await joiner.AcceptInboundStreamAsync(ct);
            await using var inviter = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
            {
                RemoteEndPoint = _inviter,
                DefaultStreamErrorCode = 0x0A,
                DefaultCloseErrorCode = 0x0B,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    ApplicationProtocols = NativeQuicConstants.AlpnProtocols(),
                    ClientCertificates = new X509CertificateCollection { _clientCert },
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                },
            }, ct);
            await using var inviterStream = await inviter.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct);

            // Either side ending ends the relay; leaving closes both connections.
            await Task.WhenAny(
                CopyAsync(joinerStream, inviterStream, _fromJoiner, ct),
                CopyAsync(inviterStream, joinerStream, _fromInviter, ct));
        }

        private static async Task CopyAsync(Stream from, Stream to, MemoryStream record, CancellationToken ct)
        {
            var buffer = new byte[4096];
            try
            {
                int read;
                while ((read = await from.ReadAsync(buffer, ct)) > 0)
                {
                    lock (record)
                    {
                        record.Write(buffer, 0, read);
                    }

                    await to.WriteAsync(buffer.AsMemory(0, read), ct);
                    await to.FlushAsync(ct);
                }
            }
            catch (Exception ex) when (ex is QuicException or IOException or OperationCanceledException)
            {
                // The other side closed.
            }
        }
    }
}
