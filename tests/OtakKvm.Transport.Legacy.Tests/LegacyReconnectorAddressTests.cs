using System.Net;
using System.Net.Sockets;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// How a reconnect round finds the peer's address: one lookup per round,
/// the last address that worked as the fallback, and logs that say which
/// endpoint was used and how far a failed round got.
/// </summary>
public class LegacyReconnectorAddressTests
{
    private const string Code = "1234567890ABCDEF";
    private const string PeerName = "peer-pc";

    private static readonly LegacyPeerContext ClientCtx = new(
        new MachineId(0xAAAA1111u), "HOST-A", Code, new SystemClock());

    [Fact]
    public void OrderAddresses_PutsTheLastGoodAddressFirst_WhileTheLookupReturnsIt()
    {
        var a = IPAddress.Parse("192.0.2.1");
        var b = IPAddress.Parse("192.0.2.2");

        LegacyReconnector.OrderAddresses([a, b], lastGood: b).ShouldBe([b, a]);
    }

    [Fact]
    public void OrderAddresses_WithoutAPreviousSession_KeepsTheLookupOrder()
    {
        var a = IPAddress.Parse("192.0.2.1");
        var b = IPAddress.Parse("192.0.2.2");

        LegacyReconnector.OrderAddresses([a, b], lastGood: null).ShouldBe([a, b]);
    }

    [Fact]
    public void OrderAddresses_DropsALinkLocalAddressWhoseZoneChanged()
    {
        // The peer's name resolved only to a link-local address, and its
        // zone id moved between interfaces (26 -> 25) during an outage.
        var stale = IPAddress.Parse("fe80::1%26");
        var fresh = IPAddress.Parse("fe80::1%25");

        LegacyReconnector.OrderAddresses([fresh], lastGood: stale).ShouldBe([fresh]);
    }

    [Theory]
    [InlineData(SocketError.ConnectionRefused, "Refused")]
    [InlineData(SocketError.TimedOut, "Timeout")]
    [InlineData(SocketError.HostUnreachable, "Unreachable")]
    [InlineData(SocketError.NetworkUnreachable, "Unreachable")]
    [InlineData(SocketError.AccessDenied, "Other")]
    public void ClassifyTcpFailure_NamesTheStage(SocketError error, string expected)
    {
        LegacyReconnector.ClassifyTcpFailure(new SocketException((int)error)).ToString().ShouldBe(expected);
    }

    [Fact]
    public void ClassifyTcpFailure_ProbeTimeoutIsATimeout()
    {
        LegacyReconnector.ClassifyTcpFailure(new OperationCanceledException()).ShouldBe(LegacyConnectFailure.Timeout);
    }

    [Fact]
    public async Task OneLookupPerRound_HoweverManyCandidates()
    {
        using var dead = new DeadPort();
        var deadPort = dead.Port;
        var lookups = 0;
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await using var reconnector = new LegacyReconnector(
            PeerName,
            [new LegacyConnectionCandidate(deadPort, MwbCompat.Garage), new LegacyConnectionCandidate(deadPort, MwbCompat.PowerToys)],
            compat => ClientCtx with { Compat = compat },
            (_, _) => Task.CompletedTask,
            log,
            new LegacyReconnectorOptions
            {
                Random = () => 0.5,
                TimeProvider = HeldClock(),

                // The wake below starts its round at once; the held clock
                // would never end a coalescing window.
                WakeCoalescingWindow = TimeSpan.Zero,
                Resolver = (_, _) =>
                {
                    Interlocked.Increment(ref lookups);
                    return Task.FromResult(new[] { IPAddress.Loopback });
                },
            });
        reconnector.Start();

        await Until(() => log.WithId(1016).Count == 1, cts.Token);

        // Before: every candidate resolved the name on its own.
        Volatile.Read(ref lookups).ShouldBe(1);

        // The second compat on the same refused endpoint is not dialled.
        log.WithId(1012).Count.ShouldBe(1);
        log.WithId(1015)[0].Prop<LegacyConnectFailure>("Reason").ShouldBe(LegacyConnectFailure.Refused);

        // Every round looks the name up again, so a moved address is found.
        reconnector.NotifyNetworkResume();
        await Until(() => log.WithId(1016).Count == 2, cts.Token);
        Volatile.Read(ref lookups).ShouldBe(2);
    }

    [Fact]
    public async Task LookupFailure_DialsTheLastAddressThatWorked()
    {
        var lookups = 0;
        await using var harness = new ServerHarness((_, _) =>
            Interlocked.Increment(ref lookups) == 1
                ? Task.FromResult(new[] { IPAddress.Loopback })
                : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)));

        await harness.DropNextSessionAsync();
        await harness.WaitForSessionAsync();

        Volatile.Read(ref lookups).ShouldBeGreaterThanOrEqualTo(2);
        var resolveFailed = harness.Log.WithId(1026).ShouldHaveSingleItem();
        resolveFailed.Prop<string>("Fallback").ShouldBe("127.0.0.1");

        // Both sessions say which endpoint they actually used.
        var connected = harness.Log.WithId(1013);
        connected.Count.ShouldBe(2);
        connected.ShouldAllBe(e => (string)e.Props["Address"]! == "127.0.0.1" && (int)e.Props["Port"]! == harness.Port);
    }

    [Fact]
    public async Task LookupFailure_WithNoAddressYet_FailsAsNameResolution()
    {
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await using var reconnector = new LegacyReconnector(
            PeerName, 15101, ClientCtx, (_, _) => Task.CompletedTask, log,
            new LegacyReconnectorOptions
            {
                Random = () => 0.5,
                TimeProvider = HeldClock(),
                Resolver = (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)),
            });
        reconnector.Start();

        await Until(() => log.WithId(1015).Count == 1, cts.Token);

        log.WithId(1015)[0].Prop<LegacyConnectFailure>("Reason").ShouldBe(LegacyConnectFailure.NameResolution);
        log.WithId(1026).ShouldHaveSingleItem().Prop<string>("Fallback").ShouldBe("none");
        log.WithId(1011).ShouldBeEmpty();
    }

    [Fact]
    public async Task HungLookup_GivesUpAfterTheResolveTimeout()
    {
        var log = new ListLogger();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var neverAnswers = new TaskCompletionSource<IPAddress[]>();

        await using var reconnector = new LegacyReconnector(
            PeerName, 15101, ClientCtx, (_, _) => Task.CompletedTask, log,
            new LegacyReconnectorOptions
            {
                Random = () => 0.5,
                TimeProvider = HeldClock(),
                ResolveTimeout = TimeSpan.FromMilliseconds(100),
                Resolver = (_, _) => neverAnswers.Task,
            });
        reconnector.Start();

        await Until(() => log.WithId(1015).Count == 1, cts.Token);

        log.WithId(1015)[0].Prop<LegacyConnectFailure>("Reason").ShouldBe(LegacyConnectFailure.NameResolution);
        log.WithId(1026).ShouldHaveSingleItem().Prop<string>("Error").ShouldContain("took longer than 100 ms");
    }

    [Fact]
    public async Task AddressLiteralHost_IsNeverLookedUp()
    {
        var lookups = 0;
        await using var harness = new ServerHarness(
            (_, _) =>
            {
                Interlocked.Increment(ref lookups);
                return Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
            },
            host: "127.0.0.1");

        await harness.WaitForSessionAsync();

        Volatile.Read(ref lookups).ShouldBe(0);
    }

    [Fact]
    public async Task PeerThatAnswersButRefusesTheHandshake_ReportsHandshake()
    {
        // Accepts TCP and hangs up at once: reachable, but no MWB session.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var acceptLoop = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(cts.Token);
            }
        });

        var log = new ListLogger();
        await using (var reconnector = new LegacyReconnector(
            "127.0.0.1", port, ClientCtx, (_, _) => Task.CompletedTask, log,
            new LegacyReconnectorOptions { Random = () => 0.5, TimeProvider = HeldClock() }))
        {
            reconnector.Start();
            await Until(() => log.WithId(1015).Count == 1, cts.Token);
        }

        log.WithId(1015)[0].Prop<LegacyConnectFailure>("Reason").ShouldBe(LegacyConnectFailure.Handshake);

        await cts.CancelAsync();
        listener.Stop();
        await Should.ThrowAsync<OperationCanceledException>(() => acceptLoop);
    }

    /// <summary>
    /// A clock whose timers fire only when a test fires them: after a failed
    /// round the reconnector sleeps until it is woken, so the log count a
    /// test waits for cannot run past it while the test is not scheduled
    /// (#54: with the real 1 s backoff, a stalled poll saw the count jump
    /// from 0 to 2 and waited for == 1 until its 60 s deadline).
    /// </summary>
    private static SteppingTimeProvider HeldClock() => new(autoFire: false);

    private static async Task Until(Func<bool> condition, CancellationToken ct)
    {
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), ct);
        }
    }

    /// <summary>A real legacy server on loopback and a reconnector that finds it through the given resolver.</summary>
    private sealed class ServerHarness : IAsyncDisposable
    {
        private readonly LegacyTcpServer _server;
        private readonly LegacyReconnector _reconnector;
        private readonly SemaphoreSlim _connected = new(0);
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(60));

        public ServerHarness(Func<string, CancellationToken, Task<IPAddress[]>> resolver, string host = PeerName)
        {
            _server = new LegacyTcpServer(
                new LegacyPeerContext(new MachineId(0xBBBB2222u), "HOST-B", Code, new SystemClock()),
                new IPEndPoint(IPAddress.Loopback, 0));
            _server.Start();
            Port = _server.LocalEndPoint.Port;
            _reconnector = new LegacyReconnector(
                host, Port, ClientCtx,
                (_, _) =>
                {
                    _connected.Release();
                    return Task.CompletedTask;
                },
                Log,
                new LegacyReconnectorOptions { Random = () => 0.5, Resolver = resolver });
            _reconnector.Start();
        }

        public ListLogger Log { get; } = new();

        public int Port { get; }

        public Task WaitForSessionAsync() => _connected.WaitAsync(_cts.Token);

        /// <summary>Wait for the next session and hang it up from the server side.</summary>
        public async Task DropNextSessionAsync()
        {
            await WaitForSessionAsync();
            var serverSide = await _server.AcceptedPeers.ReadAsync(_cts.Token);
            await serverSide.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _reconnector.DisposeAsync();
            await _server.DisposeAsync();
            _cts.Dispose();
            _connected.Dispose();
        }
    }
}
