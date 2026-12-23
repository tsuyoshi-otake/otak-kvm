using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.TestSupport;
using OtakKvm.Transport.Legacy.Clipboard;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Protocol;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;
using OtakKvm.Transport.Legacy.Wire;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// otak-kvm against <see cref="PowerToysAuthenticatedReference"/>, an
/// independent PowerToys MWB 0.103 end: the control connection and the
/// clipboard connection, dialled from either side.
/// </summary>
public sealed class PowerToysAuthenticatedInteropTests
{
    // Test value only; not a real security code.
    private const string Code = "otak-kvm-magic-test-0002";

    private static readonly MachineId OtakId = new(0xAAAA1111);
    private static readonly MachineId ReferenceId = new(0xCCCC3333);
    private static readonly uint Magic = PowerToysSaltedReference.Get24BitHash(Code);

    private readonly ListLogger _log = new();

    // ---- control connection -------------------------------------------------

    [Theory]
    [InlineData(MwbCompat.Garage)]
    [InlineData(MwbCompat.PowerToys)]
    [InlineData(MwbCompat.PowerToysSalted)]
    [InlineData(MwbCompat.PowerToysAuthenticated)]
    public async Task ReferenceDialsOurListener_AndEventsFlowBothWays(MwbCompat configured)
    {
        using var cts = Deadline();
        await using var server = StartServer(configured);
        await using var tcp = await DialAsync(server.LocalEndPoint, cts.Token);
        await using var reference = await PowerToysAuthenticatedReference.OpenAsync(
            tcp.Stream, Code, isClient: true, isClipboard: false, cts.Token);

        await IdentifyAsync(reference, "OTAK", cts.Token);
        await using var peer = await server.AcceptedPeers.ReadAsync(cts.Token);

        peer.Compat.ShouldBe(MwbCompat.PowerToysAuthenticated);
        peer.Id.ShouldBe(ReferenceId);
        peer.DisplayName.ShouldBe("PT-103");
        await AssertEventsFlowAsync(reference, peer, cts.Token);
    }

    [Fact]
    public async Task WeDialTheReference_AndEventsFlowBothWays()
    {
        using var cts = Deadline();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var referenceSide = Task.Run(async () =>
        {
            var tcp = await listener.AcceptTcpClientAsync(cts.Token);
            var end = await PowerToysAuthenticatedReference.OpenAsync(
                tcp.GetStream(), Code, isClient: false, isClipboard: false, cts.Token);
            await IdentifyAsync(end, "OTAK", cts.Token);
            return (tcp, end);
        }, cts.Token);

        await using var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
            Context(MwbCompat.PowerToysAuthenticated), _log, cts.Token);
        var (tcp, reference) = await referenceSide;
        using var closing = tcp;
        await using var closingReference = reference;

        peer.Compat.ShouldBe(MwbCompat.PowerToysAuthenticated);
        peer.Id.ShouldBe(ReferenceId);
        peer.DisplayName.ShouldBe("PT-103");
        await AssertEventsFlowAsync(reference, peer, cts.Token);
    }

    // The reference hangs up on every older scheme. A wrong code must be what
    // the failure says, whichever schemes were tried before and after.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiallingEveryScheme_EndsInTheReferences_OrSaysThatTheCodeDiffers(bool sameCode)
    {
        using var cts = Deadline();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var referenceSide = Task.Run(async () =>
        {
            while (true)
            {
                using var tcp = await listener.AcceptTcpClientAsync(cts.Token);
                try
                {
                    await using var end = await PowerToysAuthenticatedReference.OpenAsync(
                        tcp.GetStream(), sameCode ? Code : "another-code-98765432", isClient: false, isClipboard: false, cts.Token);
                    await IdentifyAsync(end, "OTAK", cts.Token);
                    await Task.Delay(Timeout.Infinite, cts.Token);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or AuthenticationTagMismatchException)
                {
                    // PowerToys closes the connection.
                }
            }
        }, cts.Token);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var connected = new TaskCompletionSource<LegacyPeer>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using (var reconnector = new LegacyReconnector(
            "127.0.0.1",
            [
                new(port, MwbCompat.Garage), new(port, MwbCompat.PowerToysAuthenticated),
                new(port, MwbCompat.PowerToysSalted), new(port, MwbCompat.PowerToys),
            ],
            compat => Context(compat),
            async (peer, ct) =>
            {
                connected.TrySetResult(peer);
                await Task.Delay(Timeout.Infinite, ct);
            },
            _log))
        {
            reconnector.Start();
            if (sameCode)
            {
                (await connected.Task.WaitAsync(cts.Token)).Compat.ShouldBe(MwbCompat.PowerToysAuthenticated);
            }
            else
            {
                (await LoggedAsync(1015, cts.Token)).Exception.ShouldNotBeNull()
                    .ToString().ShouldContain("different security code");
            }
        }

        await cts.CancelAsync();
        await Task.WhenAny(referenceSide);
    }

    [Theory]
    [InlineData(0u, "PT-103", LegacyPackageType.Handshake, "InvalidIdentification")]
    [InlineData(255u, "PT-103", LegacyPackageType.Handshake, "InvalidIdentification")]
    [InlineData(0xCCCC3333u, "", LegacyPackageType.Handshake, "InvalidIdentification")]
    [InlineData(0xCCCC3333u, "PT-103", LegacyPackageType.HandshakeAck, "InvalidIdentification")]
    [InlineData(0xAAAA1111u, "PT-103", LegacyPackageType.Handshake, "Reflected")]
    public async Task UnusableIdentification_IsRejected(uint id, string name, LegacyPackageType type, string reason)
    {
        using var cts = Deadline();
        await using var server = StartServer(MwbCompat.Garage);
        await using var tcp = await DialAsync(server.LocalEndPoint, cts.Token);
        await using var reference = await PowerToysAuthenticatedReference.OpenAsync(
            tcp.Stream, Code, isClient: true, isClipboard: false, cts.Token);

        await SendAsync(reference, Packet(type, id, name), cts.Token);

        (await LoggedAsync(1033, cts.Token)).Prop<string>("Reason").ShouldBe(reason);
        server.AcceptedPeers.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ChangedRecordInsteadOfTheIdentification_IsRejectedAsMalformed()
    {
        using var cts = Deadline();
        await using var server = StartServer(MwbCompat.Garage);
        await using var tcp = await DialAsync(server.LocalEndPoint, cts.Token);
        await using var reference = await PowerToysAuthenticatedReference.OpenAsync(
            tcp.Stream, Code, isClient: true, isClipboard: false, cts.Token);

        var record = reference.Seal(new byte[LegacyDATA.BigSize]);
        record[^1] ^= 1;
        await tcp.Stream.WriteAsync(record, cts.Token);

        var entry = await LoggedAsync(1033, cts.Token);
        entry.Prop<string>("Reason").ShouldBe("Malformed");
        entry.Level.ShouldBe(LogLevel.Information);
        server.AcceptedPeers.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task PeerWithAnotherSecurityCode_IsRejectedAsSuch()
    {
        using var cts = Deadline();
        await using var server = StartServer(MwbCompat.Garage);
        await using var tcp = await DialAsync(server.LocalEndPoint, cts.Token);

        await Should.ThrowAsync<Exception>(() => PowerToysAuthenticatedReference.OpenAsync(
            tcp.Stream, "another-code-98765432", isClient: true, isClipboard: false, cts.Token));

        var entry = await LoggedAsync(1033, cts.Token);
        entry.Prop<string>("Reason").ShouldBe("SecurityCodeMismatch");
        entry.Level.ShouldBe(LogLevel.Information);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(PowerToysAuthenticatedReference.HelloSize)]
    public async Task PeerThatStopsDuringTheSetup_IsRejectedAtTheDeadline(int helloBytes)
    {
        using var cts = Deadline();
        await using var server = StartServer(MwbCompat.Garage, detectTimeout: TimeSpan.FromMilliseconds(500));
        await using var tcp = await DialAsync(server.LocalEndPoint, cts.Token);

        await tcp.Stream.WriteAsync(
            PowerToysAuthenticatedReference.Hello(isClient: true, isClipboard: false).AsMemory(0, helloBytes), cts.Token);

        (await LoggedAsync(1033, cts.Token)).Prop<string>("Reason").ShouldBe("DetectTimeout");
    }

    [Fact]
    public async Task ChangedRecord_EndsTheSession()
    {
        using var cts = Deadline();
        await using var server = StartServer(MwbCompat.Garage);
        await using var tcp = await DialAsync(server.LocalEndPoint, cts.Token);
        await using var reference = await PowerToysAuthenticatedReference.OpenAsync(
            tcp.Stream, Code, isClient: true, isClipboard: false, cts.Token);
        await IdentifyAsync(reference, "OTAK", cts.Token);
        await using var peer = await server.AcceptedPeers.ReadAsync(cts.Token);

        var record = reference.Seal(new byte[32]);
        record[10] ^= 1;
        await tcp.Stream.WriteAsync(record, cts.Token);

        await peer.Incoming.Completion.WaitAsync(cts.Token);
    }

    // ---- clipboard connection -----------------------------------------------

    [Fact]
    public async Task ReferencePushesAnImage_AndWeReceiveIt()
    {
        using var cts = Deadline();
        await using var server = RunningClipboardServer.Start(Lite());
        await using var tcp = await DialAsync(server.EndPoint, cts.Token);
        await using var reference = await PowerToysAuthenticatedReference.OpenAsync(
            tcp.Stream, Code, isClient: true, isClipboard: true, cts.Token);
        var png = PngSample.OfLength(100_000);

        // PowerToys refuses any answer but Clipboard (69), and sends nothing
        // before our end of writing.
        (await ShakeHandsAsync(reference, LegacyPackageType.ClipboardPush, cts.Token)).ShouldBe(LegacyPackageType.Clipboard);
        (await reference.ReadRecordAsync(cts.Token)).ShouldBeEmpty();
        await reference.WriteAsync(new LegacyClipboardHeader(png.Length, "image").ToBytes(), cts.Token);
        await reference.WriteAsync(png, cts.Token);
        await reference.CompleteWritingAsync(cts.Token);

        var transfer = await server.NextAsync(cts.Token);
        transfer.Header.ShouldBe(new LegacyClipboardHeader(png.Length, "image"));
        transfer.PeerId.ShouldBe(ReferenceId);
        transfer.Payload.AsSpan().SequenceEqual(png).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false, "PeerClosed")]
    [InlineData(true, "Malformed")]
    public async Task PushThatDoesNotEndWhereItSaid_IsNotReceived(bool more, string reason)
    {
        using var cts = Deadline();
        await using var server = RunningClipboardServer.Start(Lite(), _log);
        await using (var tcp = await DialAsync(server.EndPoint, cts.Token))
        {
            await using var reference = await PowerToysAuthenticatedReference.OpenAsync(
                tcp.Stream, Code, isClient: true, isClipboard: true, cts.Token);
            await ShakeHandsAsync(reference, LegacyPackageType.ClipboardPush, cts.Token);
            (await reference.ReadRecordAsync(cts.Token)).ShouldBeEmpty();
            await reference.WriteAsync(new LegacyClipboardHeader(500, "image").ToBytes(), cts.Token);
            await reference.WriteAsync(PngSample.OfLength(500), cts.Token);
            if (more)
            {
                await reference.WriteAsync(new byte[1], cts.Token);
            }
        }

        (await LoggedAsync(6004, cts.Token)).Prop<string>("Reason").ShouldBe(reason);
        server.Received.Reader.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ReferenceThatAsksForOurClipboard_IsClosed_NotLeftWaiting()
    {
        using var cts = Deadline();
        await using var server = RunningClipboardServer.Start(Lite(), _log);
        await using var tcp = await DialAsync(server.EndPoint, cts.Token);
        await using var reference = await PowerToysAuthenticatedReference.OpenAsync(
            tcp.Stream, Code, isClient: true, isClipboard: true, cts.Token);

        await ShakeHandsAsync(reference, LegacyPackageType.Clipboard, cts.Token);

        // No end of writing: that would read as an empty, complete answer.
        await Should.ThrowAsync<IOException>(() => reference.ReadRecordAsync(cts.Token));
        (await LoggedAsync(6004, cts.Token)).Prop<string>("Reason").ShouldBe("Unsupported");
    }

    [Fact]
    public async Task ClipboardPeerWithAnotherSecurityCode_IsRejectedAsSuch()
    {
        using var cts = Deadline();
        await using var server = RunningClipboardServer.Start(Lite(), _log);
        await using var tcp = await DialAsync(server.EndPoint, cts.Token);

        await Should.ThrowAsync<Exception>(() => PowerToysAuthenticatedReference.OpenAsync(
            tcp.Stream, "another-code-98765432", isClient: true, isClipboard: true, cts.Token));

        (await LoggedAsync(6004, cts.Token)).Prop<string>("Reason").ShouldBe("SecurityCodeMismatch");
    }

    [Fact]
    public async Task LargeImage_IsPushedToTheReference_AfterItsEndOfWriting()
    {
        using var cts = Deadline();
        using var clipboard = new TcpListener(IPAddress.Loopback, 0);
        clipboard.Start();
        await using var session = await ReferenceSession.ConnectAsync(this, clipboard, cts.Token);
        var png = PngSample.OfLength(LegacyClipboardFraming.MaxInlineBytes + 1);

        await session.Ours.SendAsync(PngSample.Event(OtakId, png), cts.Token);

        using var tcp = await clipboard.AcceptTcpClientAsync(cts.Token);
        await using var reference = await PowerToysAuthenticatedReference.OpenAsync(
            tcp.GetStream(), Code, isClient: false, isClipboard: true, cts.Token);
        (await ShakeHandsAsync(reference, LegacyPackageType.Clipboard, cts.Token)).ShouldBe(LegacyPackageType.ClipboardPush);
        await Task.Delay(200, cts.Token);
        tcp.Available.ShouldBe(0);

        await reference.CompleteWritingAsync(cts.Token);
        var header = new byte[LegacyClipboardHeader.WireSize];
        await reference.ReadExactlyAsync(header, cts.Token);
        LegacyClipboardHeader.TryParse(header).ShouldBe(new LegacyClipboardHeader(png.Length, "image"));
        var received = new MemoryStream();
        await reference.CopyToAsync(received, cts.Token); // ends only at the end record
        received.ToArray().AsSpan().SequenceEqual(png).ShouldBeTrue();
        tcp.Close();
        (await LoggedAsync(6007, cts.Token)).Prop<int>("Bytes").ShouldBe(png.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnnouncedImage_IsFetchedFromTheReference_OnlyWhenItArrivedWhole(bool whole)
    {
        using var cts = Deadline();
        using var clipboard = new TcpListener(IPAddress.Loopback, 0);
        clipboard.Start();
        await using var session = await ReferenceSession.ConnectAsync(this, clipboard, cts.Token);
        var png = PngSample.OfLength(LegacyClipboardFraming.MaxInlineBytes + 1000);

        await SendAsync(session.Reference, Packet(LegacyPackageType.Clipboard, ReferenceId.Value, "PT-103"), cts.Token);

        using (var tcp = await clipboard.AcceptTcpClientAsync(cts.Token))
        {
            await using var reference = await PowerToysAuthenticatedReference.OpenAsync(
                tcp.GetStream(), Code, isClient: false, isClipboard: true, cts.Token);
            (await ShakeHandsAsync(reference, LegacyPackageType.Clipboard, cts.Token)).ShouldBe(LegacyPackageType.Clipboard);
            (await reference.ReadRecordAsync(cts.Token)).ShouldBeEmpty();
            await reference.WriteAsync(new LegacyClipboardHeader(png.Length, "image").ToBytes(), cts.Token);
            await reference.WriteAsync(png, cts.Token);
            if (whole)
            {
                await reference.CompleteWritingAsync(cts.Token);
            }
        }

        if (whole)
        {
            (await NextAsync<ClipboardImageEvent>(session.Ours, cts.Token)).Data.Span.SequenceEqual(png).ShouldBeTrue();
        }
        else
        {
            (await LoggedAsync(6003, cts.Token)).Prop<string>("Direction").ShouldBe("Inbound");
            session.Ours.State.ShouldBe(PeerState.Connected);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task File_IsTakenByTheReference_OrNotReportedAsSent(bool taken)
    {
        using var cts = Deadline();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var sending = new LegacyClipboardChannelClient(Lite(MwbCompat.PowerToysAuthenticated)).SendAsync(
            (IPEndPoint)listener.LocalEndpoint, LegacyClipboardHeader.ForFile(3, "a.txt"), new byte[] { 1, 2, 3 }, cts.Token);

        using var tcp = await listener.AcceptTcpClientAsync(cts.Token);
        await using var reference = await PowerToysAuthenticatedReference.OpenAsync(
            tcp.GetStream(), Code, isClient: false, isClipboard: true, cts.Token);
        (await ShakeHandsAsync(reference, LegacyPackageType.Clipboard, cts.Token)).ShouldBe(LegacyPackageType.ClipboardPush);
        if (!taken)
        {
            tcp.Close(); // no session with this machine
            await Should.ThrowAsync<LegacyTransferNotReceivedException>(() => sending);
            return;
        }

        await reference.CompleteWritingAsync(cts.Token);
        var header = new byte[LegacyClipboardHeader.WireSize];
        await reference.ReadExactlyAsync(header, cts.Token);
        LegacyClipboardHeader.TryParse(header).ShouldBe(new LegacyClipboardHeader(3, @"file:\a.txt"));
        var received = new MemoryStream();
        await reference.CopyToAsync(received, cts.Token);
        received.ToArray().ShouldBe(new byte[] { 1, 2, 3 });
        sending.IsCompleted.ShouldBeFalse();
        tcp.Close();
        await sending;
    }

    // ---- helpers --------------------------------------------------------------

    private static CancellationTokenSource Deadline()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        return cts;
    }

    private static LegacyPeerContext Context(
        MwbCompat compat, int? remoteClipboardPort = null, LegacyClipboardPulls? pulls = null) =>
        new(OtakId, "OTAK", Code, new SystemClock(), compat, ClipboardPulls: pulls, RemoteClipboardPort: remoteClipboardPort);

    private static LegacyPeerLite Lite(MwbCompat compat = MwbCompat.Garage) => new(OtakId, "OTAK", Code, compat);

    private LegacyTcpServer StartServer(
        MwbCompat configured, TimeSpan? detectTimeout = null, int? clipboardPort = null, LegacyClipboardPulls? pulls = null)
    {
        var server = new LegacyTcpServer(
            Context(configured, clipboardPort, pulls), new IPEndPoint(IPAddress.Loopback, 0), _log, detectTimeout);
        server.Start();
        return server;
    }

    private static async Task<Connection> DialAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(endpoint, ct);
        return new Connection(tcp);
    }

    private static LegacyDATA Packet(LegacyPackageType type, uint source, string name)
    {
        var packet = new LegacyDATA { Type = type, Id = 77, Src = source, Des = 255 };
        packet.WriteMachineName(name);
        return packet;
    }

    private static async Task SendAsync(Stream reference, LegacyDATA packet, CancellationToken ct)
    {
        var writer = new LegacyFrameWriter(reference, Magic);
        await writer.WriteAsync(packet, ct);
        await writer.FlushAsync(ct);
    }

    /// <summary>0.103's whole identification: one Handshake each way.</summary>
    private static async Task IdentifyAsync(Stream reference, string expectedName, CancellationToken ct)
    {
        await SendAsync(reference, Packet(LegacyPackageType.Handshake, ReferenceId.Value, "PT-103"), ct);
        var answer = await new LegacyFrameReader(reference, Magic).ReadAsync(ct);
        answer.Outcome.ShouldBe(FrameReadOutcome.Valid);
        answer.Packet.Type.ShouldBe(LegacyPackageType.Handshake);
        answer.Packet.Src.ShouldBe(OtakId.Value);
        answer.Packet.ReadMachineName().ShouldBe(expectedName);
    }

    private static async Task AssertEventsFlowAsync(Stream reference, LegacyPeer peer, CancellationToken ct)
    {
        await SendAsync(reference, Packet(LegacyPackageType.Heartbeat, ReferenceId.Value, "PT-103"), ct);
        await NextAsync<PeerHeartbeatEvent>(peer, ct);

        await peer.SendAsync(
            new KeyEvent
            {
                Origin = OtakId,
                Target = ReferenceId,
                TimestampUnixNs = 0,
                VirtualKey = 0x41,
                ScanCode = 0x1E,
                State = KeyState.Down,
            },
            ct);
        var reader = new LegacyFrameReader(reference, Magic);
        while (true)
        {
            var frame = await reader.ReadAsync(ct);
            frame.Outcome.ShouldBe(FrameReadOutcome.Valid);

            // PowerToys 0.103 closes a connection that shakes hands again.
            frame.Packet.Type.ShouldNotBe(LegacyPackageType.Handshake);
            frame.Packet.Type.ShouldNotBe(LegacyPackageType.HandshakeAck);
            if (frame.Packet.Type == LegacyPackageType.Keyboard)
            {
                return;
            }
        }
    }

    private static async Task<T> NextAsync<T>(LegacyPeer peer, CancellationToken ct)
        where T : InputEvent
    {
        while (true)
        {
            if (await peer.Incoming.ReadAsync(ct) is T wanted)
            {
                return wanted;
            }
        }
    }

    /// <summary>The clipboard connection's 64-byte exchange; returns the type we were sent.</summary>
    private static async Task<LegacyPackageType> ShakeHandsAsync(Stream reference, LegacyPackageType type, CancellationToken ct)
    {
        await reference.WriteAsync(Packet(type, ReferenceId.Value, "PT-103").AsBytes()[..LegacyDATA.BigSize].ToArray(), ct);
        var answer = new byte[LegacyDATA.BigSize];
        await reference.ReadExactlyAsync(answer, ct);
        return LegacyDATA.FromBytes(answer).Type;
    }

    private async Task<ListLogger.Entry> LoggedAsync(int id, CancellationToken ct)
    {
        while (_log.WithId(id).Count == 0)
        {
            await Task.Delay(10, ct);
        }

        return _log.WithId(id)[0];
    }

    private sealed class Connection(TcpClient tcp) : IAsyncDisposable
    {
        public NetworkStream Stream => tcp.GetStream();

        public ValueTask DisposeAsync()
        {
            tcp.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A control session with the reference, whose clipboard port is <c>clipboard</c>.</summary>
    private sealed class ReferenceSession(
        LegacyTcpServer server, Connection tcp, PowerToysAuthenticatedReference reference, LegacyPeer ours) : IAsyncDisposable
    {
        public PowerToysAuthenticatedReference Reference => reference;

        /// <summary>Our end of the session.</summary>
        public LegacyPeer Ours => ours;

        public static async Task<ReferenceSession> ConnectAsync(
            PowerToysAuthenticatedInteropTests test, TcpListener clipboard, CancellationToken ct)
        {
            // Configured for another scheme: the transfer follows the session's.
            var server = test.StartServer(
                MwbCompat.Garage, clipboardPort: ((IPEndPoint)clipboard.LocalEndpoint).Port, pulls: new LegacyClipboardPulls());
            var tcp = await DialAsync(server.LocalEndPoint, ct);
            var reference = await PowerToysAuthenticatedReference.OpenAsync(
                tcp.Stream, Code, isClient: true, isClipboard: false, ct);
            await IdentifyAsync(reference, "OTAK", ct);
            return new ReferenceSession(server, tcp, reference, await server.AcceptedPeers.ReadAsync(ct));
        }

        public async ValueTask DisposeAsync()
        {
            await ours.DisposeAsync();
            await tcp.DisposeAsync();
            await reference.DisposeAsync();
            await server.DisposeAsync();
        }
    }
}
