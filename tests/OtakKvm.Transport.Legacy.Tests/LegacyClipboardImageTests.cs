using System.Net;
using System.Net.Sockets;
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
/// Clipboard images over the MWB protocol: small ones as packets on the
/// control connection, larger ones over the clipboard port, sent there by us
/// and fetched from there when the peer announces them (#75).
/// </summary>
public sealed class LegacyClipboardImageTests
{
    private const string Code = "1234567890ABCDEF";
    private const int Inline = LegacyClipboardFraming.MaxInlineBytes;
    private static readonly MachineId Self = new(0xAAAA1111u);
    private static readonly MachineId Mwb = new(0xBBBB2222u);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    // ---- packets ------------------------------------------------------------

    private static IReadOnlyList<LegacyDATA> Packets(byte[] png, int firstId = 1)
    {
        var id = firstId - 1;
        return LegacyClipboardFraming.EncodeImage(png, Mwb, MachineId.None, () => ++id);
    }

    private static InputEvent? Feed(LegacyClipboardReassembler reassembler, IEnumerable<LegacyDATA> packets)
    {
        InputEvent? done = null;
        foreach (var packet in packets)
        {
            done = reassembler.TryConsume(packet, 42);
        }

        return done;
    }

    [Theory]
    [InlineData(PngSample.MinLength)]
    [InlineData(96)]
    [InlineData(Inline)]
    public void InlineImage_RoundTrips_WithoutThePadding(int length)
    {
        var png = PngSample.OfLength(length);
        var packets = Packets(png, firstId: 10);

        packets.SkipLast(1).ShouldAllBe(p => p.Type == LegacyPackageType.ClipboardImage && p.Des == (uint)255);
        packets[^1].Type.ShouldBe(LegacyPackageType.ClipboardDataEnd);
        var image = Feed(new LegacyClipboardReassembler(), packets).ShouldBeOfType<ClipboardImageEvent>();
        image.Data.Span.SequenceEqual(png).ShouldBeTrue();
        image.MimeType.ShouldBe(ClipboardPng.MimeType);
        image.Origin.ShouldBe(Mwb);
        image.Target.ShouldBe(MachineId.None);
        image.TimestampUnixNs.ShouldBe(42);

        // Both connections of a machine carry the same packets, and this is
        // how the bridge recognises the second copy.
        image.Sequence.ShouldBe(packets[^1].Id);
    }

    [Fact]
    public void InlineImage_OverTheLimit_IsNotEncoded()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => Packets(PngSample.OfLength(Inline + 1)));
    }

    [Fact]
    public void ImageAfterACutOffText_IsAssembledAlone()
    {
        var reassembler = new LegacyClipboardReassembler();
        var text = LegacyClipboardFraming.Encode("cut off", Mwb, MachineId.None, () => 1);
        reassembler.TryConsume(text[0], 0).ShouldBeNull();
        var png = PngSample.OfLength();

        Feed(reassembler, Packets(png)).ShouldBeOfType<ClipboardImageEvent>().Data.ToArray().ShouldBe(png);
    }

    [Fact]
    public void InlineImage_ThatIsNoPng_IsDroppedWithItsKind()
    {
        var reassembler = new LegacyClipboardReassembler();

        Feed(reassembler, Packets(new byte[200])).ShouldBeNull();

        var drop = reassembler.LastDrop.ShouldNotBeNull();
        drop.Kind.ShouldBe(LegacyClipboardKind.Image);
        drop.Failure.ShouldBe(MwbClipboardDecodeFailure.InvalidPng);
    }

    [Fact]
    public void Payload_IsCutToThePng_AndRefusedOverTheSharedLimit()
    {
        var png = PngSample.OfLength(300);
        LegacyClipboardImage.TryCreate((byte[])[.. png, .. new byte[212]], Mwb, MachineId.None, 1, 2, out var failure)
            .ShouldNotBeNull().Data.ToArray().ShouldBe(png);
        failure.ShouldBe(MwbClipboardDecodeFailure.None);

        LegacyClipboardImage.TryCreate(PngSample.OfLength(ClipboardPng.MaxBytes + 1), Mwb, MachineId.None, 1, 2, out failure)
            .ShouldBeNull();
        failure.ShouldBe(MwbClipboardDecodeFailure.TooLarge);
    }

    // ---- sessions -----------------------------------------------------------

    private static LegacyPeerContext Context(MachineId id, int? remoteClipboardPort = null, LegacyClipboardPulls? pulls = null) =>
        new(id, $"HOST-{id.Value:X}", Code, new SystemClock(),
            ClipboardPulls: pulls, RemoteClipboardPort: remoteClipboardPort);

    private static LegacyPeerLite Lite(MachineId id) => new(id, $"HOST-{id.Value:X}", Code);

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

    private static async Task<ListLogger.Entry> LoggedAsync(ListLogger log, int id, CancellationToken ct)
    {
        while (log.WithId(id).Count == 0)
        {
            await Task.Delay(10, ct);
        }

        return log.WithId(id)[0];
    }

    private static KeyEvent Key() => new()
    {
        Origin = Self,
        Target = MachineId.None,
        TimestampUnixNs = 0,
        VirtualKey = 0x41,
        ScanCode = 0x1E,
        State = KeyState.Down,
    };

    [Fact]
    public async Task ImageUpToTheInlineLimit_GoesOverTheControlConnection_AndInputFollowsIt()
    {
        using var cts = new CancellationTokenSource(Deadline);
        await using var server = new LegacyTcpServer(Context(Mwb), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();

        // No clipboard port is open: an image sent there would be lost.
        using var dead = new DeadPort();
        await using var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, Context(Self, dead.Port), ct: cts.Token);
        await using var remote = await server.AcceptedPeers.ReadAsync(cts.Token);
        var png = PngSample.OfLength(Inline);

        await peer.SendAsync(PngSample.Event(Self, png), cts.Token);
        await peer.SendAsync(Key(), cts.Token);

        (await NextAsync<ClipboardImageEvent>(remote, cts.Token)).Data.Span.SequenceEqual(png).ShouldBeTrue();
        await NextAsync<KeyEvent>(remote, cts.Token);
    }

    // MWB and otak-kvm both listen for transfers one port below the control port.
    [Fact]
    public async Task LargerImage_IsPushedToThePortBelowTheControlPort_AsMwbDoes()
    {
        using var cts = new CancellationTokenSource(Deadline);
        var log = new ListLogger();
        await using var ports = await PortPair.StartAsync(cts.Token);
        await using var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", ports.Control.LocalEndPoint.Port, Context(Self), log, cts.Token);
        await using var remote = await ports.Control.AcceptedPeers.ReadAsync(cts.Token);
        var png = PngSample.OfLength(Inline + 1);

        await peer.SendAsync(PngSample.Event(Self, png), cts.Token);

        var transfer = await ports.Clipboard.NextAsync(cts.Token);
        transfer.Header.ShouldBe(new LegacyClipboardHeader(png.Length, "image"));
        transfer.PeerId.ShouldBe(Self);
        transfer.Payload.AsSpan().SequenceEqual(png).ShouldBeTrue();
        var sent = await LoggedAsync(log, 6007, cts.Token);
        sent.Level.ShouldBe(LogLevel.Information);
        sent.Prop<int>("Bytes").ShouldBe(png.Length);
        sent.Prop<MachineId>("PeerId").ShouldBe(Mwb);
    }

    [Fact]
    public async Task LargerImage_ThatThePeerDoesNotTake_IsLoggedAsNotReceived()
    {
        using var cts = new CancellationTokenSource(Deadline);
        var log = new ListLogger();
        await using var clipboard = RunningClipboardServer.Start(
            Lite(Mwb), onTransfer: _ => throw new InvalidOperationException("not kept"));
        await using var server = new LegacyTcpServer(Context(Mwb), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        await using var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, Context(Self, clipboard.EndPoint.Port), log, cts.Token);

        await peer.SendAsync(PngSample.Event(Self, PngSample.OfLength(Inline + 1)), cts.Token);

        var dropped = await LoggedAsync(log, 6003, cts.Token);
        dropped.Level.ShouldBe(LogLevel.Warning);
        dropped.Prop<string>("Reason").ShouldBe("NotReceived");
        log.WithId(6007).ShouldBeEmpty();
    }

    // MWB receives only when the handshake says ClipboardPush (79); after any
    // other it sends its own clipboard. Our own server takes both.
    [Fact]
    public async Task LargerImage_IsPushedWithTheHandshakeMwbReceivesOn()
    {
        using var cts = new CancellationTokenSource(Deadline);
        await using var clipboard = MwbClipboardPort.Start("image", PngSample.OfLength(seed: 9));
        await using var server = new LegacyTcpServer(
            Context(Self, clipboard.Port), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        await using var mwb = await MwbSession.ConnectAsync(server, cts.Token);
        var png = PngSample.OfLength(Inline + 1);

        await mwb.Ours.SendAsync(PngSample.Event(Self, png), cts.Token);

        (await clipboard.Pushed.WaitAsync(cts.Token)).AsSpan().SequenceEqual(png).ShouldBeTrue();
        clipboard.LastHandshake.ShouldBe(LegacyPackageType.ClipboardPush);
    }

    // A clipboard port that takes the connection and then says nothing.
    [Fact]
    public async Task PushThatHangs_DoesNotHoldUpInput_AndEndsWhenNewerContentIsSent()
    {
        using var cts = new CancellationTokenSource(Deadline);
        var log = new ListLogger();
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        await using var server = new LegacyTcpServer(Context(Mwb), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        await using var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, Context(Self, ((IPEndPoint)silent.LocalEndpoint).Port), log, cts.Token);
        await using var remote = await server.AcceptedPeers.ReadAsync(cts.Token);

        await peer.SendAsync(PngSample.Event(Self, PngSample.OfLength(Inline + 1)), cts.Token);
        using var hanging = await silent.AcceptTcpClientAsync(cts.Token);
        await peer.SendAsync(Key(), cts.Token);
        await NextAsync<KeyEvent>(remote, cts.Token);
        log.WithId(6003).ShouldBeEmpty();

        await peer.SendAsync(
            new ClipboardTextEvent { Origin = Self, Target = MachineId.None, TimestampUnixNs = 0, Text = "newer" }, cts.Token);

        (await NextAsync<ClipboardTextEvent>(remote, cts.Token)).Text.ShouldBe("newer");
        var dropped = await LoggedAsync(log, 6003, cts.Token);
        dropped.Level.ShouldBe(LogLevel.Information);
        dropped.Prop<string>("Direction").ShouldBe("Outbound");
        dropped.Prop<string>("Reason").ShouldBe("Superseded");
        peer.State.ShouldBe(PeerState.Connected);
    }

    [Fact]
    public async Task PushThatHangs_EndsWithTheSession()
    {
        using var cts = new CancellationTokenSource(Deadline);
        var log = new ListLogger();
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        await using var server = new LegacyTcpServer(Context(Mwb), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, Context(Self, ((IPEndPoint)silent.LocalEndpoint).Port), log, cts.Token);
        await peer.SendAsync(PngSample.Event(Self, PngSample.OfLength(Inline + 1)), cts.Token);
        using var hanging = await silent.AcceptTcpClientAsync(cts.Token);

        await peer.DisposeAsync();

        (await LoggedAsync(log, 6003, cts.Token)).Prop<string>("Reason").ShouldBe("SessionEnded");
    }

    [Fact]
    public async Task PushToAClosedPort_IsLogged_AndTheSessionGoesOn()
    {
        using var cts = new CancellationTokenSource(Deadline);
        var log = new ListLogger();
        using var dead = new DeadPort();
        await using var server = new LegacyTcpServer(Context(Mwb), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        await using var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, Context(Self, dead.Port), log, cts.Token);
        await using var remote = await server.AcceptedPeers.ReadAsync(cts.Token);

        await peer.SendAsync(PngSample.Event(Self, PngSample.OfLength(Inline + 1)), cts.Token);

        var dropped = await LoggedAsync(log, 6003, cts.Token);
        dropped.Level.ShouldBe(LogLevel.Warning);
        dropped.Prop<string>("Reason").ShouldBe("PeerUnreachable");
        await peer.SendAsync(Key(), cts.Token);
        await NextAsync<KeyEvent>(remote, cts.Token);
    }

    // ---- announced images ---------------------------------------------------

    [Fact]
    public async Task AnnouncedImage_IsFetchedOnce_ThoughBothConnectionsAnnounceIt()
    {
        using var cts = new CancellationTokenSource(Deadline);
        var png = PngSample.OfLength(Inline + 1000);
        await using var clipboard = MwbClipboardPort.Start("image", [.. png, .. new byte[70_000]]);
        await using var server = new LegacyTcpServer(
            Context(Self, clipboard.Port, new LegacyClipboardPulls()), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        await using var first = await MwbSession.ConnectAsync(server, cts.Token);
        await using var second = await MwbSession.ConnectAsync(server, cts.Token);

        // The session that reads the announcement first delivers the image, so
        // the second one is announced only after the first was read.
        await first.SendAsync(LegacyPackageType.Clipboard, id: 77, cts.Token);
        await first.SendAsync(LegacyPackageType.Heartbeat, id: 78, cts.Token);
        await NextAsync<PeerHeartbeatEvent>(first.Ours, cts.Token);
        await second.SendAsync(LegacyPackageType.Clipboard, id: 77, cts.Token);

        var image = await NextAsync<ClipboardImageEvent>(first.Ours, cts.Token);
        image.Data.Span.SequenceEqual(png).ShouldBeTrue();
        image.Origin.ShouldBe(Mwb);
        image.Sequence.ShouldBe(77);

        // The second session has read its announcement once it read what follows.
        await second.SendAsync(LegacyPackageType.Heartbeat, id: 78, cts.Token);
        await NextAsync<PeerHeartbeatEvent>(second.Ours, cts.Token);
        clipboard.Connections.ShouldBe(1);
        clipboard.LastHandshake.ShouldBe(LegacyPackageType.Clipboard);

        await first.SendAsync(LegacyPackageType.Clipboard, id: 79, cts.Token);
        (await NextAsync<ClipboardImageEvent>(first.Ours, cts.Token)).Sequence.ShouldBe(79);
        clipboard.Connections.ShouldBe(2);
    }

    [Theory]
    [InlineData("text", 5_000_000L, "Unsupported", LogLevel.Information)]
    [InlineData(@"C:\Users\someone\secret-report.xlsx", 5_000_000L, "Unsupported", LogLevel.Information)]
    [InlineData("image", 50_000_000L, "TooLarge", LogLevel.Warning)]
    [InlineData("image", -1L, "TooLarge", LogLevel.Warning)]
    public async Task OtherAnnouncedContent_IsNotRead(string label, long size, string reason, LogLevel level)
    {
        using var cts = new CancellationTokenSource(Deadline);
        var log = new ListLogger();
        await using var clipboard = MwbClipboardPort.Start(label, [], announcedSize: size);
        await using var server = new LegacyTcpServer(
            Context(Self, clipboard.Port, new LegacyClipboardPulls()), new IPEndPoint(IPAddress.Loopback, 0), log);
        server.Start();
        await using var mwb = await MwbSession.ConnectAsync(server, cts.Token);

        await mwb.SendAsync(LegacyPackageType.Clipboard, id: 77, cts.Token);

        var dropped = await LoggedAsync(log, 6003, cts.Token);
        dropped.Prop<string>("Direction").ShouldBe("Inbound");
        dropped.Prop<string>("Reason").ShouldBe(reason);
        dropped.Level.ShouldBe(level);
        dropped.Message.ShouldNotContain("secret");
        mwb.Ours.State.ShouldBe(PeerState.Connected);
    }

    [Fact]
    public async Task Announcement_IsNotAnswered_WhenSharingIsOff_OrForAnotherMachine()
    {
        using var cts = new CancellationTokenSource(Deadline);
        await using var clipboard = MwbClipboardPort.Start("image", PngSample.OfLength());
        await using var off = new LegacyTcpServer(Context(Self, clipboard.Port), new IPEndPoint(IPAddress.Loopback, 0));
        await using var on = new LegacyTcpServer(
            Context(Self, clipboard.Port, new LegacyClipboardPulls()), new IPEndPoint(IPAddress.Loopback, 0));
        off.Start();
        on.Start();
        await using var toOff = await MwbSession.ConnectAsync(off, cts.Token);
        await using var toOn = await MwbSession.ConnectAsync(on, cts.Token);

        await toOff.SendAsync(LegacyPackageType.Clipboard, id: 77, cts.Token);
        await toOn.SendAsync(LegacyPackageType.Clipboard, id: 77, cts.Token, source: new MachineId(0xCCCC3333u));
        foreach (var session in new[] { toOff, toOn })
        {
            await session.SendAsync(LegacyPackageType.Heartbeat, id: 78, cts.Token);
            await NextAsync<PeerHeartbeatEvent>(session.Ours, cts.Token);
        }

        await Task.Delay(200, cts.Token);
        clipboard.Connections.ShouldBe(0);
    }

    /// <summary>A control listener and a clipboard listener on the port below it.</summary>
    private sealed class PortPair(LegacyTcpServer control, RunningClipboardServer clipboard) : IAsyncDisposable
    {
        public LegacyTcpServer Control => control;

        public RunningClipboardServer Clipboard => clipboard;

        public static async Task<PortPair> StartAsync(CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var clipboard = RunningClipboardServer.Start(Lite(Mwb));
                var control = new LegacyTcpServer(
                    Context(Mwb), new IPEndPoint(IPAddress.Loopback, clipboard.EndPoint.Port + 1));
                try
                {
                    control.Start();
                    return new PortPair(control, clipboard);
                }
                catch (SocketException)
                {
                    // The next port is taken: try another pair.
                    await control.DisposeAsync();
                    await clipboard.DisposeAsync();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await control.DisposeAsync();
            await clipboard.DisposeAsync();
        }
    }

    /// <summary>An MWB machine's connection to our listener, which can send any packet.</summary>
    private sealed class MwbSession(TcpClient tcp, MwbSecureStreams streams, LegacyFrameWriter writer, LegacyPeer ours)
        : IAsyncDisposable
    {
        /// <summary>Our end of the connection.</summary>
        public LegacyPeer Ours => ours;

        public static async Task<MwbSession> ConnectAsync(LegacyTcpServer server, CancellationToken ct)
        {
            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(IPAddress.Loopback, server.LocalEndPoint.Port, ct);
            var streams = await MwbSecureStreams.OpenAsync(tcp.GetStream(), Code, MwbCompat.Garage, LegacyHandshake.Channel, ct);
            var writer = new LegacyFrameWriter(streams.EncryptStream, streams.Magic);
            var result = await LegacyHandshake.PerformClientAsync(
                new LegacyFrameReader(streams.DecryptStream, streams.Magic), writer, Mwb, "MWB", ct);
            result.Outcome.ShouldBe(HandshakeOutcome.Ok);
            return new MwbSession(tcp, streams, writer, await server.AcceptedPeers.ReadAsync(ct));
        }

        public async Task SendAsync(LegacyPackageType type, int id, CancellationToken ct, MachineId? source = null)
        {
            var packet = new LegacyDATA { Type = type, Id = id, Src = (source ?? Mwb).Value, Des = 255 };
            packet.WriteMachineName("MWB");
            await writer.WriteAsync(packet, ct);
            await writer.FlushAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            await ours.DisposeAsync();
            try
            {
                await streams.DisposeAsync();
            }
            catch (IOException)
            {
                // Our end is gone already.
            }

            tcp.Dispose();
        }
    }

    /// <summary>MWB's clipboard port: receives a push, and answers every other connection with what is on its clipboard.</summary>
    private sealed class MwbClipboardPort : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _run;
        private readonly TaskCompletionSource<byte[]> _pushed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _connections;

        private MwbClipboardPort(string label, byte[] content, long size)
        {
            _listener.Start();
            _run = Task.Run(() => RunAsync(new LegacyClipboardHeader(size, label), content));
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Connections => Volatile.Read(ref _connections);

        public LegacyPackageType LastHandshake { get; private set; }

        /// <summary>The payload of the first push.</summary>
        public Task<byte[]> Pushed => _pushed.Task;

        public static MwbClipboardPort Start(string label, byte[] content, long? announcedSize = null) =>
            new(label, content, announcedSize ?? content.Length);

        private async Task RunAsync(LegacyClipboardHeader header, byte[] content)
        {
            while (true)
            {
                using var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
                try
                {
                    await using var streams = await MwbSecureStreams.AcceptAsync(
                        tcp.GetStream(), Code, MwbCompat.Garage, LegacyClipboardHandshake.Channel,
                        TimeSpan.FromSeconds(10), _stop.Token);
                    var asked = await LegacyClipboardHandshake.ExchangeAsync(
                        streams.EncryptStream, streams.DecryptStream, LegacyClipboardHandshake.Build(Mwb, "MWB"), _stop.Token);
                    LastHandshake = asked.Type;
                    if (asked.Type == LegacyPackageType.ClipboardPush)
                    {
                        var pushed = new byte[(await LegacyClipboardChannelServer.ReadHeaderAsync(
                            streams.DecryptStream, _stop.Token)).DataSize];
                        await streams.DecryptStream.ReadExactlyAsync(pushed, _stop.Token);
                        _pushed.TrySetResult(pushed);
                        continue;
                    }

                    await streams.EncryptStream.WriteAsync(header.ToBytes(), _stop.Token);
                    await streams.EncryptStream.WriteAsync(content, _stop.Token);
                }
                catch (IOException)
                {
                    // The caller hung up after the header.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _listener.Dispose();
            _stop.Dispose();
        }
    }
}
