using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// A legacy session over real loopback sockets notices a dead or silent
/// peer and says why it ended (#2).
/// </summary>
public class LegacyPeerLivenessTests
{
    private const string Code = "1234567890ABCDEF";
    private static readonly MachineId ClientId = new(0xAAAA1111u);
    private static readonly MachineId ServerId = new(0xBBBB2222u);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    private static LegacyPeerContext ServerContext() => new(ServerId, "HOST-B", Code, new SystemClock());

    private static LegacyPeerContext ClientContext(LegacyLiveness? liveness) =>
        new(ClientId, "HOST-A", Code, new SystemClock(), Liveness: liveness);

    private static KeyEvent Key(ushort vk) => new()
    {
        Origin = ClientId,
        Target = ServerId,
        TimestampUnixNs = 0,
        VirtualKey = vk,
        ScanCode = 0,
        State = KeyState.Down,
    };

    private static MouseMoveEvent Move() => new()
    {
        Origin = ClientId,
        Target = ServerId,
        TimestampUnixNs = 0,
        DeltaX = 1,
        DeltaY = 1,
    };

    private static PeerHeartbeatEvent Heartbeat() => new()
    {
        Origin = ServerId,
        Target = ClientId,
        TimestampUnixNs = 0,
    };

    private static ListLogger.Entry SingleEnd(ListLogger log, int id) =>
        log.Entries.Where(e => e.Id.Id == id && e.Level >= LogLevel.Information).ShouldHaveSingleItem(
            string.Join(Environment.NewLine, log.Entries.Select(e => $"{e.Level} {e.Id.Id} {e.Message}")));

    [Fact]
    public async Task SilentPeer_IsClosedAfterMaxSilence()
    {
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(Deadline);
        var limit = TimeSpan.FromMilliseconds(300);

        var started = Stopwatch.StartNew();
        await using var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port,
            ClientContext(LegacyLiveness.Default with { MaxSilence = limit }), log, cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);

        await peer.Incoming.Completion.WaitAsync(cts.Token);
        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));

        peer.State.ShouldBe(PeerState.Lost);
        var end = SingleEnd(log, 1022);
        end.Level.ShouldBe(LogLevel.Warning);
        end.Prop<string>("Pump").ShouldBe("Liveness");
        end.Prop<string>("Reason").ShouldBe("IdleTimeout");
        end.Prop<bool>("Steady").ShouldBeFalse();
        end.Prop<long>("LimitMs").ShouldBe(300);
        end.Prop<long>("SilenceMs").ShouldBeGreaterThanOrEqualTo(300);
        log.WithId(1021).Where(e => e.Level >= LogLevel.Information).ShouldBeEmpty();

        // Input for a dead session fails instead of piling up.
        await Should.ThrowAsync<ChannelClosedException>(async () => await peer.SendAsync(Key(65), cts.Token));
    }

    [Fact]
    public async Task SilentPeer_WithoutMaxSilence_StaysConnected()
    {
        // MWB stays silent for minutes; that alone must never end a session.
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(Deadline);

        await using var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port,
            ClientContext(LegacyLiveness.Default with { IdleTimeout = TimeSpan.FromMilliseconds(200) }), log, cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);

        await Task.Delay(TimeSpan.FromSeconds(1.5), cts.Token);

        peer.State.ShouldBe(PeerState.Connected);
        log.WithId(1022).ShouldBeEmpty();
    }

    [Fact]
    public async Task HeartbeatBurst_DoesNotArmTheIdleTimeout()
    {
        // MWB answers the handshake and our Hello with a couple of
        // heartbeats, then goes quiet for a minute or more.
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(Deadline);

        await using var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port,
            ClientContext(LegacyLiveness.Default with { IdleTimeout = TimeSpan.FromMilliseconds(300) }), log, cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);
        for (var i = 0; i < 3; i++)
        {
            await serverSide.SendAsync(Heartbeat(), cts.Token);
        }

        await Task.Delay(TimeSpan.FromSeconds(1.5), cts.Token);

        peer.State.ShouldBe(PeerState.Connected);
        log.WithId(1022).ShouldBeEmpty();
    }

    [Fact]
    public async Task SteadyHeartbeats_KeepTheSession_AndTheirSilenceEndsIt()
    {
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var idle = TimeSpan.FromSeconds(2);

        await using var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port,
            ClientContext(LegacyLiveness.Default with { IdleTimeout = idle }), log, cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);

        // Heartbeats every 100 ms until the peer counts them as steady (4 s
        // without a gap above 1 s; one stall on a loaded runner starts that
        // over, so neither a fixed window nor the 1 s idle timeout this used
        // was enough on two CI cores), then idle + 0.5 s more: past one idle
        // timeout with the limit applying, the session stays up.
        var sending = Stopwatch.StartNew();
        TimeSpan? steadyAt = null;
        while (steadyAt is not { } at || sending.Elapsed - at < idle + TimeSpan.FromSeconds(0.5))
        {
            await serverSide.SendAsync(Heartbeat(), cts.Token);
            await Task.Delay(100, cts.Token);
            if (steadyAt is null && peer.HeartbeatsSteady)
            {
                steadyAt = sending.Elapsed;
            }

            sending.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), "the heartbeats never became steady");
        }

        steadyAt!.Value.ShouldBeGreaterThanOrEqualTo(idle * 2);

        peer.State.ShouldBe(PeerState.Connected);
        log.WithId(1022).ShouldBeEmpty();

        // Completion only fires once the heartbeat events are read.
        var silent = Stopwatch.StartNew();
        await foreach (var _ in peer.Incoming.ReadAllAsync(cts.Token))
        {
        }

        silent.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));

        var end = SingleEnd(log, 1022);
        end.Prop<string>("Pump").ShouldBe("Liveness");
        end.Prop<string>("Reason").ShouldBe("IdleTimeout");
        end.Prop<bool>("Steady").ShouldBeTrue();
        end.Prop<long>("LimitMs").ShouldBe((long)idle.TotalMilliseconds);
        peer.State.ShouldBe(PeerState.Lost);
    }

    [Fact]
    public async Task BothSides_GetTheTcpProbes()
    {
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        using var cts = new CancellationTokenSource(Deadline);

        await using var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, ClientContext(null), ct: cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);

        foreach (var socket in new[] { peer.Socket, serverSide.Socket })
        {
            ((int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!).ShouldNotBe(0);
            socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime).ShouldBe(LegacyTcpProbes.KeepAliveTimeSeconds);
            socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval).ShouldBe(LegacyTcpProbes.KeepAliveIntervalSeconds);
            socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount).ShouldBe(LegacyTcpProbes.KeepAliveRetryCount);
            socket.GetSocketOption(SocketOptionLevel.Tcp, LegacyTcpProbes.TcpMaxRetransmitTime).ShouldBe(LegacyTcpProbes.MaxRetransmitSeconds);
        }
    }

    [Fact]
    public async Task ConnectionReset_IsTheReason()
    {
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        await using var proxy = new ResettingTcpProxy(server.LocalEndPoint.Port);
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(Deadline);

        await using var peer = await LegacyPeer.ConnectAsync("127.0.0.1", proxy.Port, ClientContext(null), log, cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);

        proxy.ResetAllClients();
        await peer.Incoming.Completion.WaitAsync(cts.Token);

        var end = SingleEnd(log, 1022);
        end.Level.ShouldBe(LogLevel.Warning);
        end.Prop<string>("Pump").ShouldBe("Read");
        end.Prop<string>("Reason").ShouldBe("Reset");
        end.Exception.ShouldNotBeNull();
    }

    [Fact]
    public async Task CleanClose_IsTheReason_AndDisposingLogsNothingAboveDebug()
    {
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(Deadline);

        // Disposing the far peer is not a clean close: Windows sends an RST
        // when the socket still holds unread bytes (the trailing handshake
        // frames), so the FIN comes from a proxy that keeps reading.
        await using var proxy = new ResettingTcpProxy(server.LocalEndPoint.Port);
        var peer = await LegacyPeer.ConnectAsync("127.0.0.1", proxy.Port, ClientContext(null), log, cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);

        proxy.EndClientsGracefully();
        await peer.Incoming.Completion.WaitAsync(cts.Token);
        await peer.DisposeAsync();

        var end = SingleEnd(log, 1021);
        end.Level.ShouldBe(LogLevel.Information);
        end.Prop<string>("Pump").ShouldBe("Read");
        end.Prop<string>("Reason").ShouldBe("StreamEnded");
        log.WithId(1022).ShouldBeEmpty();
    }

    [Fact]
    public async Task DisposeFirst_IsLoggedAsDisposed_AtDebug()
    {
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(Deadline);

        var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, ClientContext(null), log, cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);

        await peer.DisposeAsync();

        var ended = log.WithId(1021).ShouldHaveSingleItem();
        ended.Level.ShouldBe(LogLevel.Debug);
        ended.Prop<string>("Pump").ShouldBe("Session");
        ended.Prop<string>("Reason").ShouldBe("Disposed");
        log.Entries.Where(e => e.Level >= LogLevel.Warning).ShouldBeEmpty();
    }

    [Fact]
    public async Task PeerThatStopsReading_IsClosedAfterTheWriteTimeout_AndMovesMergeOnlyOnce()
    {
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        await using var proxy = new ResettingTcpProxy(server.LocalEndPoint.Port, clientReceiveBufferSize: 1024);
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(Deadline);
        var writeTimeout = TimeSpan.FromSeconds(1);

        await using var peer = await LegacyPeer.ConnectAsync(
            "127.0.0.1", proxy.Port,
            ClientContext(LegacyLiveness.Default with { WriteTimeout = writeTimeout }), log, cts.Token);
        await using var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);
        peer.Socket.SendBufferSize = 1024;

        proxy.StopReadingClients();

        // Far more than both small buffers hold, so a write blocks. Keys
        // are never merged; the moves after them start one merge episode.
        for (var i = 0; i < 20_000; i++)
        {
            await peer.SendAsync(Key((ushort)(65 + (i % 26))), cts.Token);
        }

        for (var i = 0; i < 10; i++)
        {
            await peer.SendAsync(Move(), cts.Token);
        }

        var stalled = Stopwatch.StartNew();
        await peer.Incoming.Completion.WaitAsync(cts.Token);
        stalled.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));

        var backedUp = log.WithId(1032).ShouldHaveSingleItem();
        backedUp.Level.ShouldBe(LogLevel.Warning);
        backedUp.Prop<int>("Capacity").ShouldBe(256);

        var end = SingleEnd(log, 1022);
        end.Prop<string>("Pump").ShouldBe("Write");
        end.Prop<string>("Reason").ShouldBe("WriteTimeout");
        end.Prop<long>("TimeoutMs").ShouldBe(1000);
        peer.State.ShouldBe(PeerState.Lost);
        await Should.ThrowAsync<ChannelClosedException>(async () => await peer.SendAsync(Key(65), cts.Token));
    }

    [Fact]
    public async Task Reconnector_SaysHowItSawTheDrop()
    {
        await using var server = new LegacyTcpServer(ServerContext(), new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var connected = new SemaphoreSlim(0);

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", server.LocalEndPoint.Port, ClientContext(null),
            (_, _) =>
            {
                connected.Release();
                return Task.CompletedTask;
            },
            log);
        reconnector.Start();

        await connected.WaitAsync(cts.Token);
        var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);
        await serverSide.DisposeAsync();

        while (log.WithId(1014).Count == 0)
        {
            await Task.Delay(20, cts.Token);
        }

        // A clean close reaches the read pump right away; the 1 s socket
        // poll only wins when the kernel read lags behind the FIN.
        log.WithId(1014)[0].Prop<string>("DetectedBy").ShouldBeOneOf("Session", "SocketPoll");
    }

    [Fact]
    public async Task DropWait_EndedSession_IsSeenBySession()
    {
        var connectedChecks = 0;

        var detectedBy = await LegacyReconnector.WaitForPeerDropAsync(
            Task.CompletedTask, () => Interlocked.Increment(ref connectedChecks) > 0, TimeSpan.FromSeconds(30), CancellationToken.None);

        detectedBy.ShouldBe("Session");
        connectedChecks.ShouldBe(0);
    }

    [Fact]
    public async Task DropWait_ClosedSocketWhileTheSessionLags_IsSeenBySocketPoll()
    {
        var sessionEnded = new TaskCompletionSource();
        var polls = 0;

        var detectedBy = await LegacyReconnector.WaitForPeerDropAsync(
            sessionEnded.Task, () => Interlocked.Increment(ref polls) < 3, TimeSpan.FromMilliseconds(10), CancellationToken.None)
            .WaitAsync(Deadline);

        detectedBy.ShouldBe("SocketPoll");
        polls.ShouldBe(3);
    }

    [Fact]
    public async Task DropWait_Cancelled_Throws()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Should.ThrowAsync<OperationCanceledException>(
            LegacyReconnector.WaitForPeerDropAsync(new TaskCompletionSource().Task, () => true, TimeSpan.FromMilliseconds(10), cts.Token)
                .WaitAsync(Deadline));
    }
}
