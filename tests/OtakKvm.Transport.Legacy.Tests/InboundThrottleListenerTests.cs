using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Clipboard;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// Both MWB listeners keep admitting a legitimate peer while one source
/// floods them with connections that never prove the shared key, and log
/// that source once per interval (#33). The flood comes from 127.0.0.2, a
/// loopback address of its own, so it counts as another source.
/// </summary>
public sealed class InboundThrottleListenerTests
{
    // Test value only; not a real security code.
    private const string Code = "throttle-test-code-0123";

    private static readonly IPAddress Attacker = IPAddress.Parse("127.0.0.2");
    private static readonly MachineId ServerId = new(0xBBBB2222);
    private static readonly MachineId ClientId = new(0xAAAA1111);

    private readonly ListLogger _log = new();

    [Fact]
    public async Task TwentyBadHandshakesPerSecond_DoNotKeepALegitimatePeerOutForFiveSeconds()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(30));
        var throttle = new InboundThrottle();
        await using var server = StartServer(throttle);
        var flood = FloodAsync(server.LocalEndPoint, perSecond: 20, TimeSpan.FromSeconds(3), cts.Token);
        await Task.Delay(500, cts.Token);

        var stopwatch = Stopwatch.StartNew();
        await using var client = await LegacyPeer.ConnectAsync(
            "127.0.0.1", server.LocalEndPoint.Port, ClientContext(), ct: cts.Token);
        await using var accepted = await server.AcceptedPeers.ReadAsync(cts.Token);
        stopwatch.Stop();
        var sent = await flood;

        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        accepted.Id.ShouldBe(ClientId);
        sent.ShouldBe(60);
        throttle.Refused.ShouldBeGreaterThan(sent / 2);
        await Task.Delay(300, cts.Token);
        var rejected = _log.WithId(1033);
        rejected.ShouldHaveSingleItem().Prop<string>("Endpoint").ShouldStartWith("127.0.0.2:");
        rejected[0].Prop<int>("NotLogged").ShouldBe(0);
    }

    [Fact]
    public async Task RejectionsOfOneSource_AreOneLinePerInterval_AndTheNextLineCountsTheOthers()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(30));
        var time = new ManualTime(new DateTimeOffset(2026, 10, 13, 0, 0, 0, TimeSpan.Zero));
        var limits = InboundThrottleLimits.Default with { FailuresBeforeCooldown = 1000 };
        await using var server = StartServer(new InboundThrottle(limits, time));

        // The server logs before it closes, so each close follows its decision.
        for (var i = 0; i < 4; i++)
        {
            await SendGarbageAsync(server.LocalEndPoint, cts.Token);
        }

        var first = _log.WithId(1033).ShouldHaveSingleItem();
        first.Prop<string>("Reason").ShouldBe("UnknownScheme");
        first.Prop<int>("NotLogged").ShouldBe(0);

        time.Advance(TimeSpan.FromSeconds(60));
        await SendGarbageAsync(server.LocalEndPoint, cts.Token);

        var lines = _log.WithId(1033);
        lines.Count.ShouldBe(2);
        lines[1].Prop<string>("Reason").ShouldBe("UnknownScheme");
        lines[1].Prop<int>("NotLogged").ShouldBe(3);
    }

    [Fact]
    public async Task ALegitimatePeerThatReconnectsAgainAndAgain_IsNeverCooledDown()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(30));
        await using var server = StartServer(new InboundThrottle());

        for (var i = 0; i < 4; i++)
        {
            await using var client = await LegacyPeer.ConnectAsync(
                "127.0.0.1", server.LocalEndPoint.Port, ClientContext(), ct: cts.Token);
            await using var accepted = await server.AcceptedPeers.ReadAsync(cts.Token);
            accepted.Id.ShouldBe(ClientId);
        }

        _log.WithId(1033).ShouldBeEmpty();
    }

    [Fact]
    public async Task ASourceWhoseSetupsKeepFailing_IsRefusedAsCoolingDown_AndThatIsLogged()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(30));
        var throttle = new InboundThrottle(CoolDownAfterOneFailure());
        await using var server = StartServer(throttle);

        var lines = await SendGarbageUntilCoolingDownAsync(server.LocalEndPoint, 1033, cts.Token);

        lines[0].Prop<string>("Reason").ShouldBe("UnknownScheme");
        throttle.Refused.ShouldBe(1);
    }

    [Fact]
    public async Task ClipboardListener_UnderTwentyBadHandshakesPerSecond_StillReceivesALegitimateTransfer()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(30));
        var throttle = new InboundThrottle();
        await using var server = RunningClipboardServer.Start(ServerLite(), _log, throttle: throttle);
        var flood = FloodAsync(server.EndPoint, perSecond: 20, TimeSpan.FromSeconds(3), cts.Token);
        await Task.Delay(500, cts.Token);

        var stopwatch = Stopwatch.StartNew();
        await SendFileAsync(server.EndPoint, cts.Token);
        var transfer = await server.NextAsync(cts.Token);
        stopwatch.Stop();
        var sent = await flood;

        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        transfer.PeerId.ShouldBe(ClientId);
        sent.ShouldBe(60);
        throttle.Refused.ShouldBeGreaterThan(sent / 2);
        await Task.Delay(300, cts.Token);
        var rejected = _log.WithId(6004);
        rejected.ShouldHaveSingleItem().Prop<string>("Endpoint").ShouldStartWith("127.0.0.2:");
        rejected[0].Prop<int>("NotLogged").ShouldBe(0);
    }

    [Fact]
    public async Task ClipboardListener_ASenderThatSendsAgainAndAgain_IsNeverCooledDown()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(30));
        await using var server = RunningClipboardServer.Start(ServerLite(), _log, throttle: new InboundThrottle());

        for (var i = 0; i < 4; i++)
        {
            await SendFileAsync(server.EndPoint, cts.Token);
            (await server.NextAsync(cts.Token)).PeerId.ShouldBe(ClientId);
        }

        _log.WithId(6004).ShouldBeEmpty();
    }

    [Fact]
    public async Task ClipboardListener_RejectionsOfOneSource_AreOneLinePerInterval_AndTheNextLineCountsTheOthers()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(30));
        var time = new ManualTime(new DateTimeOffset(2026, 10, 13, 0, 0, 0, TimeSpan.Zero));
        var limits = InboundThrottleLimits.Default with { FailuresBeforeCooldown = 1000 };
        await using var server = RunningClipboardServer.Start(
            ServerLite(), _log, throttle: new InboundThrottle(limits, time));

        await SendGarbageAsync(server.EndPoint, cts.Token);
        var first = (await WaitForLinesAsync(6004, 1, cts.Token)).ShouldHaveSingleItem();
        first.Prop<string>("Reason").ShouldBe("UnknownScheme");
        first.Prop<int>("NotLogged").ShouldBe(0);
        for (var i = 0; i < 3; i++)
        {
            await SendGarbageAsync(server.EndPoint, cts.Token);
        }

        // Those three lines are left out, so nothing shows when the last
        // decision landed; give it time before the clock passes the interval.
        await Task.Delay(300, cts.Token);
        time.Advance(TimeSpan.FromSeconds(60));
        await SendGarbageAsync(server.EndPoint, cts.Token);

        var lines = await WaitForLinesAsync(6004, 2, cts.Token);
        lines.Count.ShouldBe(2);
        lines[1].Prop<string>("Reason").ShouldBe("UnknownScheme");
        lines[1].Prop<int>("NotLogged").ShouldBe(3);
    }

    [Fact]
    public async Task ClipboardListener_ASourceWhoseSetupsKeepFailing_IsRefusedAsCoolingDown_AndThatIsLogged()
    {
        using var cts = Timeout(TimeSpan.FromSeconds(30));
        var throttle = new InboundThrottle(CoolDownAfterOneFailure());
        await using var server = RunningClipboardServer.Start(ServerLite(), _log, throttle: throttle);

        var lines = await SendGarbageUntilCoolingDownAsync(server.EndPoint, 6004, cts.Token);

        lines[0].Prop<string>("Reason").ShouldBe("UnknownScheme");
        throttle.Refused.ShouldBe(1);
    }

    private LegacyTcpServer StartServer(InboundThrottle throttle)
    {
        var ctx = new LegacyPeerContext(ServerId, "HOST-B", Code, new SystemClock());
        var server = new LegacyTcpServer(
            ctx, new IPEndPoint(IPAddress.Loopback, 0), _log, throttle: throttle);
        server.Start();
        return server;
    }

    private static LegacyPeerContext ClientContext() =>
        new(ClientId, "HOST-A", Code, new SystemClock());

    private static LegacyPeerLite ServerLite() => new(ServerId, "HOST-B", Code);

    private static Task SendFileAsync(IPEndPoint endpoint, CancellationToken ct) =>
        new LegacyClipboardChannelClient(new LegacyPeerLite(ClientId, "HOST-A", Code)).SendAsync(
            endpoint, LegacyClipboardHeader.ForFile(16, "a.txt"), new byte[16], push: true, ct: ct);

    // Opens perSecond connections from the attacker every second for the
    // whole duration, each sending random bytes; returns how many were
    // opened. Paced against the clock, since a single delay overshoots by up
    // to a timer tick (about 15.6 ms on Windows).
    private static async Task<int> FloodAsync(
        IPEndPoint target, int perSecond, TimeSpan duration, CancellationToken ct)
    {
        var connections = new List<Task>();
        var total = (int)(perSecond * duration.TotalSeconds);
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < total; i++)
        {
            var due = TimeSpan.FromSeconds((double)i / perSecond) - stopwatch.Elapsed;
            if (due > TimeSpan.Zero)
            {
                await Task.Delay(due, ct);
            }

            connections.Add(SendGarbageAsync(target, ct));
        }

        await Task.WhenAll(connections);
        return connections.Count;
    }

    // Long enough for the salted scheme's header and probe, so detection
    // runs the salted key derivation before it gives up.
    private static async Task SendGarbageAsync(IPEndPoint target, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.Bind(new IPEndPoint(Attacker, 0));
            await socket.ConnectAsync(target, ct);
            await socket.SendAsync(RandomNumberGenerator.GetBytes(256), ct);
            var buffer = new byte[4096];
            while (await socket.ReceiveAsync(buffer, ct) > 0)
            {
            }
        }
        catch (SocketException)
        {
            // refused or reset: the listener closed it all the same
        }
    }

    // One failed setup starts a long cooldown, and every rejection is logged.
    private static InboundThrottleLimits CoolDownAfterOneFailure() => InboundThrottleLimits.Default with
    {
        FailuresBeforeCooldown = 1,
        Cooldown = TimeSpan.FromMinutes(10),
        RejectLogInterval = TimeSpan.Zero,
    };

    // Sends garbage until a rejection line says SourceCoolingDown, at most 5
    // times: the cooldown starts when the listener ends the failed setup,
    // which can come just after the client saw the close.
    private async Task<IReadOnlyList<ListLogger.Entry>> SendGarbageUntilCoolingDownAsync(
        IPEndPoint target, int id, CancellationToken ct)
    {
        for (var sent = 1; sent <= 5; sent++)
        {
            await SendGarbageAsync(target, ct);
            var lines = await WaitForLinesAsync(id, sent, ct);
            if (lines[^1].Prop<string>("Reason") == "SourceCoolingDown")
            {
                return lines;
            }
        }

        throw new ShouldAssertException("No connection was refused as SourceCoolingDown.");
    }

    // The clipboard listener closes a connection before it logs the
    // rejection, so the close alone does not show that the line is in.
    private async Task<IReadOnlyList<ListLogger.Entry>> WaitForLinesAsync(int id, int count, CancellationToken ct)
    {
        while (true)
        {
            var lines = _log.WithId(id);
            if (lines.Count >= count)
            {
                return lines;
            }

            await Task.Delay(10, ct);
        }
    }

    private static CancellationTokenSource Timeout(TimeSpan after)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(after);
        return cts;
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
