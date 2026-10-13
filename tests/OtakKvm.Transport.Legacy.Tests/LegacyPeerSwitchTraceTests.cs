using System.Net;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// A legacy session over real loopback sockets logs what it wrote and read
/// right after a switch to that peer, and why the trace ended (1039, #6).
/// </summary>
public class LegacyPeerSwitchTraceTests
{
    private const string Code = "1234567890ABCDEF";
    private static readonly MachineId ClientId = new(0xAAAA1111u);
    private static readonly MachineId ServerId = new(0xBBBB2222u);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    private static LegacyPeerContext ServerContext() => new(ServerId, "HOST-B", Code, new SystemClock());

    private static LegacyPeerContext ClientContext() => new(ClientId, "HOST-A", Code, new SystemClock());

    private static MachineFocusEvent Focus(MachineId target) => new()
    {
        Origin = ClientId,
        Target = target,
        TimestampUnixNs = 0,
        EntryX = 0,
        EntryY = 32768,
    };

    private static MouseMoveEvent Move(MachineId target, MachineId? origin = null) => new()
    {
        Origin = origin ?? ClientId,
        Target = target,
        TimestampUnixNs = 0,
        DeltaX = 7,
        DeltaY = 9,
    };

    private static async Task ReadMovesAsync(LegacyPeer side, int count, CancellationToken ct)
    {
        for (var read = 0; read < count;)
        {
            if (await side.Incoming.ReadAsync(ct) is MouseMoveEvent)
            {
                read++;
            }
        }
    }

    [Fact]
    public async Task SwitchThenReset_LogsWhatWasSent_AndTheReason()
    {
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        await using var proxy = new ResettingTcpProxy(server.LocalEndPoint.Port);
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(Deadline);

        await using var peer = await LegacyPeer.ConnectAsync("127.0.0.1", proxy.Port, ClientContext(), log, cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);

        await peer.SendAsync(Focus(peer.Id), cts.Token);
        await peer.SendAsync(Move(peer.Id), cts.Token);
        await peer.SendAsync(Move(peer.Id), cts.Token);
        await ReadMovesAsync(serverSide, 2, cts.Token);

        proxy.ResetAllClients();
        await peer.Incoming.Completion.WaitAsync(cts.Token);

        var trace = log.WithId(1039).ShouldHaveSingleItem();
        trace.Level.ShouldBe(LogLevel.Warning);
        trace.Prop<MachineId>("PeerId").ShouldBe(peer.Id);
        trace.Prop<PeerDirection>("Direction").ShouldBe(PeerDirection.Outbound);
        trace.Prop<string>("Outcome").ShouldBe("Reset");
        trace.Prop<long>("ElapsedMs").ShouldBeLessThan(1000);
        trace.Prop<int>("Switches").ShouldBe(1);
        trace.Prop<int>("SentPackets").ShouldBe(2);
        trace.Prop<long>("SentBytes").ShouldBe(64);
        trace.Prop<string>("Packets").ShouldContain("Out Mouse:Move 32B Peer");
        trace.Prop<string>("Counts").ShouldContain("Out Mouse:Move=2");

        // The trace comes just before the line that says why the session ended.
        var entries = log.Entries.ToList();
        var end = entries.FindIndex(e => e.Id.Id == 1022);
        end.ShouldBeGreaterThan(entries.FindIndex(e => e.Id.Id == 1039));
        entries[end].Prop<string>("Reason").ShouldBe("Reset");
    }

    [Fact]
    public async Task SwitchWithTheSessionUp_LogsWindowEnded_Once()
    {
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(Deadline);

        var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, ClientContext(), log, cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);

        await peer.SendAsync(Focus(peer.Id), cts.Token);
        await peer.SendAsync(Move(peer.Id), cts.Token);
        await ReadMovesAsync(serverSide, 1, cts.Token);
        await serverSide.SendAsync(Move(ClientId, origin: ServerId), cts.Token);
        await ReadMovesAsync(peer, 1, cts.Token);
        while (log.WithId(1039).Count == 0)
        {
            await Task.Delay(50, cts.Token);
        }

        var trace = log.WithId(1039).ShouldHaveSingleItem();
        trace.Level.ShouldBe(LogLevel.Information);
        trace.Prop<string>("Outcome").ShouldBe("WindowEnded");
        // The window is a Task.Delay, which can fire up to one 15.6 ms timer
        // tick before the clock the trace reads says the second is up.
        trace.Prop<long>("ElapsedMs").ShouldBeGreaterThanOrEqualTo((long)LegacySwitchTrace.Window.TotalMilliseconds - 16);
        trace.Prop<int>("SentPackets").ShouldBe(1);
        trace.Prop<int>("ReceivedPackets").ShouldBeGreaterThanOrEqualTo(1);
        trace.Prop<string>("Packets").ShouldStartWith("+");
        trace.Prop<string>("Packets").ShouldContain("Out Mouse:Move 32B Peer");
        trace.Prop<string>("Packets").ShouldContain("In Mouse:Move 32B Self");
        trace.Prop<string>("Counts").ShouldContain("In Mouse:Move=1");
        peer.State.ShouldBe(PeerState.Connected);

        await peer.DisposeAsync();
        log.WithId(1039).Count.ShouldBe(1);
    }

    [Fact]
    public async Task ClipboardAfterTheSwitch_IsListedByType_NeverByText()
    {
        const string Text = "TRACE-CLIPBOARD-TEXT-7319";
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(Deadline);

        await using var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, ClientContext(), log, cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);

        await peer.SendAsync(Focus(peer.Id), cts.Token);
        await peer.SendAsync(
            new ClipboardTextEvent { Origin = ClientId, Target = peer.Id, TimestampUnixNs = 0, Text = Text },
            cts.Token);
        while (await serverSide.Incoming.ReadAsync(cts.Token) is not ClipboardTextEvent)
        {
        }

        while (log.WithId(1039).Count == 0)
        {
            await Task.Delay(50, cts.Token);
        }

        var trace = log.WithId(1039).ShouldHaveSingleItem();
        trace.Prop<string>("Counts").ShouldContain("Out ClipboardText=");
        trace.Prop<string>("Counts").ShouldContain("Out ClipboardDataEnd=1");
        trace.Prop<string>("Packets").ShouldContain("Out ClipboardText 64B Peer");
        trace.Message.ShouldNotContain(Text);
        trace.Message.ShouldNotContain("7319");
    }

    [Fact]
    public async Task GarbageAfterTheSwitch_IsListedAsInvalid()
    {
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        await using var proxy = new ResettingTcpProxy(server.LocalEndPoint.Port);
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(Deadline);

        await using var peer = await LegacyPeer.ConnectAsync("127.0.0.1", proxy.Port, ClientContext(), log, cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);

        await peer.SendAsync(Focus(peer.Id), cts.Token);
        await peer.SendAsync(Move(peer.Id), cts.Token);
        await ReadMovesAsync(serverSide, 1, cts.Token);

        // The client finishes its handshake on its own Ack, so the server's
        // remaining handshake frames can still be on their way. A move back
        // that the client has read comes after all of them, so the injected
        // bytes start at a frame boundary.
        await serverSide.SendAsync(Move(ClientId, origin: ServerId), cts.Token);
        await ReadMovesAsync(peer, 1, cts.Token);

        // Bytes that do not decrypt to a frame.
        var garbage = new byte[96];
        new Random(6).NextBytes(garbage);
        proxy.InjectToClients(garbage);
        while (log.WithId(1025).Count == 0)
        {
            await Task.Delay(20, cts.Token);
        }

        proxy.ResetAllClients();
        await peer.Incoming.Completion.WaitAsync(cts.Token);

        var trace = log.WithId(1039).ShouldHaveSingleItem();
        trace.Prop<string>("Packets").ShouldContain("In Invalid");
        trace.Prop<string>("Counts").ShouldContain("In Invalid");
    }

    [Fact]
    public async Task NoSwitchToThisPeer_NoTrace()
    {
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        await using var proxy = new ResettingTcpProxy(server.LocalEndPoint.Port);
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(Deadline);

        await using var peer = await LegacyPeer.ConnectAsync("127.0.0.1", proxy.Port, ClientContext(), log, cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);

        // A switch to another machine, then input for this one.
        await peer.SendAsync(Focus(new MachineId(0xCCCC3333u)), cts.Token);
        await peer.SendAsync(Move(peer.Id), cts.Token);
        await ReadMovesAsync(serverSide, 1, cts.Token);

        proxy.ResetAllClients();
        await peer.Incoming.Completion.WaitAsync(cts.Token);

        log.WithId(1022).ShouldHaveSingleItem().Prop<string>("Reason").ShouldBe("Reset");
        log.WithId(1039).ShouldBeEmpty();
    }
}
