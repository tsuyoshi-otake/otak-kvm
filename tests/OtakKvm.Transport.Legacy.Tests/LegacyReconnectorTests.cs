using System.Net;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

public class LegacyReconnectorTests
{
    private const string Code = "1234567890ABCDEF";

    private static readonly double[] LadderSeconds = [1, 2, 4, 8, 16, 30, 30];

    [Theory]
    [InlineData(0.0, 0.8)]
    [InlineData(0.5, 1.0)]
    [InlineData(0.999999, 1.2)]
    public void Backoff_FollowsTheLadderWithinTwentyPercent(double random, double factor)
    {
        var backoff = LegacyReconnector.CreateBackoff(() => random);

        foreach (var seconds in LadderSeconds)
        {
            backoff.NextDelay().TotalSeconds.ShouldBe(seconds * factor, tolerance: 0.001);
        }
    }

    [Fact]
    public void Backoff_WithRealJitter_StaysInRange()
    {
        var backoff = LegacyReconnector.CreateBackoff(random: null);
        var ratios = new List<double>();

        for (var round = 0; round < 210; round++)
        {
            if (round % LadderSeconds.Length == 0)
            {
                backoff.Reset();
            }

            var rung = LadderSeconds[round % LadderSeconds.Length];
            var delay = backoff.NextDelay().TotalSeconds;
            delay.ShouldBeInRange(rung * 0.8, rung * 1.2);
            ratios.Add(delay / rung);
        }

        // Not all identical: the spread is real.
        ratios.Distinct().Count().ShouldBeGreaterThan(1);
    }

    [Fact]
    public async Task ManyWakes_WhileSleeping_BuyOneExtraRound()
    {
        // Accepts TCP and hangs up at once, so every round fails fast.
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var accepts = 0;
        var acceptLoop = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(cts.Token);
                Interlocked.Increment(ref accepts);
            }
        });

        var log = new ListLogger();
        var clientCtx = new LegacyPeerContext(
            new MachineId(0xAAAA1111u), "HOST-A", Code, new SystemClock());

        // The backoff sleeps and the coalescing window end only when the
        // test fires them, so no round starts behind its back however late
        // the test is scheduled (#56: on the real 1 s backoff a stalled
        // poll saw the sleep count jump past 1).
        var clock = new SteppingTimeProvider(autoFire: false);
        var window = TimeSpan.FromMilliseconds(200);
        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", port, clientCtx, (_, _) => Task.CompletedTask, log,
            new LegacyReconnectorOptions { Random = () => 0.5, TimeProvider = clock, WakeCoalescingWindow = window });
        reconnector.Start();

        // First round failed and the loop sleeps its 1 s rung.
        await Until(() => log.WithId(1016).Count == 1, cts.Token);
        Volatile.Read(ref accepts).ShouldBe(1);

        for (var i = 0; i < 10; i++)
        {
            reconnector.NotifyNetworkResume();
        }

        // The first wake ended the sleep; the others arrived while the
        // coalescing window was still open. Close it.
        await Until(() => clock.HasPending(window), cts.Token);
        clock.FirePending();

        await Until(() => Volatile.Read(ref accepts) >= 2 && log.WithId(1016).Count >= 2, cts.Token);

        // The next sleep is a full rung (1 s) that the test never ends, so
        // only a wake left over from the burst could start another round.
        // Without the drain the spare wake ended that sleep at once.
        await Task.Delay(TimeSpan.FromMilliseconds(400), cts.Token);
        Volatile.Read(ref accepts).ShouldBe(2);
        log.WithId(1017).Count.ShouldBe(1);
        log.WithId(1016)[1].Prop<long>("DelayMs").ShouldBe(1000);

        await cts.CancelAsync();
        listener.Stop();
        await Should.ThrowAsync<OperationCanceledException>(() => acceptLoop);
    }

    [Fact]
    public async Task PeerThatDropsRightAfterTheHandshake_ClimbsTheBackoff()
    {
        await using var harness = DroppingServerHarness.Start(new ManualTimestamp());

        await harness.DropNextSessionAsync();
        await harness.DropNextSessionAsync();

        // Before the fix every TCP connect reset the ladder, so a peer that
        // hung up right after the handshake was redialled every second.
        harness.BackoffDelaysMs().ShouldBe([1000L, 2000L]);
    }

    [Fact]
    public async Task SessionThatLasted_StartsTheBackoffOver()
    {
        var clock = new ManualTimestamp();
        await using var harness = DroppingServerHarness.Start(clock);

        await harness.DropNextSessionAsync();
        await harness.DropNextSessionAsync(beforeDrop: () => clock.Advance(TimeSpan.FromSeconds(61)));

        harness.BackoffDelaysMs().ShouldBe([1000L, 1000L]);
    }

    [Fact]
    public async Task Reconnector_ReconnectsAfterServerDrop()
    {
        var clock = new SystemClock();
        var serverCtx = new LegacyPeerContext(
            new MachineId(0xBBBB2222u), "HOST-B", Code, clock);
        var clientCtx = new LegacyPeerContext(
            new MachineId(0xAAAA1111u), "HOST-A", Code, clock);

        await using var server = new LegacyTcpServer(
            serverCtx, new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var port = server.LocalEndPoint.Port;

        // Generous timeout so parallel-suite CPU contention doesn't starve
        // the reconnect loop's 1-second backoff into a test failure.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var connectedPeers = new List<LegacyPeer>();
        var connectedSem = new SemaphoreSlim(0);

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", port, clientCtx,
            async (peer, _) =>
            {
                connectedPeers.Add(peer);
                connectedSem.Release();
                await Task.CompletedTask;
            });

        reconnector.Start();

        // First connection
        await connectedSem.WaitAsync(cts.Token);
        connectedPeers.Count.ShouldBe(1);

        // Drop the server side of the first session — the reconnector
        // should notice and start the retry cycle.
        var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);
        await serverSide.DisposeAsync();

        // Repeatedly nudge while waiting for the second connection. Under
        // heavy CPU load, the read pump can take noticeable time to observe
        // the TCP FIN, so the first NotifyNetworkResume call can land before
        // the loop is actually sleeping in WhenAny. Keep kicking.
        var secondConnect = connectedSem.WaitAsync(cts.Token);
        while (!secondConnect.IsCompleted)
        {
            reconnector.NotifyNetworkResume();
            var winner = await Task.WhenAny(
                secondConnect,
                Task.Delay(TimeSpan.FromMilliseconds(500), cts.Token));
            if (winner == secondConnect)
            {
                break;
            }
        }

        await secondConnect;
        connectedPeers.Count.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Reconnector_AgainstDeadPort_BacksOffAndRetries()
    {
        using var dead = new DeadPort();
        var deadPort = dead.Port;

        var clock = new SystemClock();
        var clientCtx = new LegacyPeerContext(
            new MachineId(0xAAAA1111u), "HOST-A", Code, clock);

        var attemptCount = 0;
        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", deadPort, clientCtx,
            (_, _) =>
            {
                Interlocked.Increment(ref attemptCount);
                return Task.CompletedTask;
            });

        reconnector.Start();

        // Let a few backoff cycles run, each should fail.
        // Resume-notify to keep delays short so the test stays quick.
        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(500);
            reconnector.NotifyNetworkResume();
        }

        // The dead port means the onConnected callback should never have
        // fired.
        attemptCount.ShouldBe(0);
    }

    private static async Task Until(Func<bool> condition, CancellationToken ct)
    {
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), ct);
        }
    }

    /// <summary>Timestamps move only when the test says so; timers stay real.</summary>
    private sealed class ManualTimestamp : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>
    /// A real legacy server plus a reconnector dialling it, where the test
    /// decides when each server-side session hangs up.
    /// </summary>
    private sealed class DroppingServerHarness : IAsyncDisposable
    {
        private readonly LegacyTcpServer _server;
        private readonly LegacyReconnector _reconnector;
        private readonly ListLogger _log = new();
        private readonly SemaphoreSlim _connected = new(0);
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(60));

        private DroppingServerHarness(TimeProvider clock)
        {
            var systemClock = new SystemClock();
            _server = new LegacyTcpServer(
                new LegacyPeerContext(new MachineId(0xBBBB2222u), "HOST-B", Code, systemClock),
                new IPEndPoint(IPAddress.Loopback, 0));
            _server.Start();
            _reconnector = new LegacyReconnector(
                "127.0.0.1", _server.LocalEndPoint.Port,
                new LegacyPeerContext(new MachineId(0xAAAA1111u), "HOST-A", Code, systemClock),
                (_, _) =>
                {
                    _connected.Release();
                    return Task.CompletedTask;
                },
                _log,
                new LegacyReconnectorOptions { Random = () => 0.5, TimeProvider = clock });
            _reconnector.Start();
        }

        public static DroppingServerHarness Start(TimeProvider clock) => new(clock);

        /// <summary>Wait for the next session, hang it up from the server side, and wait for the loop's next sleep.</summary>
        public async Task DropNextSessionAsync(Action? beforeDrop = null)
        {
            var sleepsBefore = _log.WithId(1016).Count;

            // The client side has recorded its connect time once this fires.
            await _connected.WaitAsync(_cts.Token);
            var serverSide = await _server.AcceptedPeers.ReadAsync(_cts.Token);
            beforeDrop?.Invoke();
            await serverSide.DisposeAsync();

            await Until(() => _log.WithId(1016).Count > sleepsBefore, _cts.Token);
        }

        public long[] BackoffDelaysMs() =>
            _log.WithId(1016).Select(e => e.Prop<long>("DelayMs")).ToArray();

        public async ValueTask DisposeAsync()
        {
            await _reconnector.DisposeAsync();
            await _server.DisposeAsync();
            _cts.Dispose();
            _connected.Dispose();
        }
    }
}
