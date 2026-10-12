using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// What a long outage writes to the log (#16): the first failed round, a
/// round after a wake and a round whose Reason changed log as before; the
/// other rounds log at Trace without stacks, and a summary (1035) every
/// 10 minutes says the peer is still down.
/// </summary>
public sealed class LegacyReconnectorOutageLoggingTests : IAsyncDisposable
{
    private const string Code = "1234567890ABCDEF";

    private static readonly LegacyPeerContext ClientCtx = new(
        new MachineId(0xAAAA1111u), "HOST-A", Code, new SystemClock());

    private static readonly int[] RoundEvents =
    [
        KvmLogEvents.ReconnectAttemptStarted.Id,
        KvmLogEvents.ReconnectCandidateProbing.Id,
        KvmLogEvents.ReconnectCandidateRejected.Id,
        KvmLogEvents.ReconnectAttemptFailed.Id,
        KvmLogEvents.ReconnectBackoff.Id,
        KvmLogEvents.ReconnectResolveFailed.Id,
    ];

    private readonly HangUpListener _listener = new();

    public ValueTask DisposeAsync() => _listener.DisposeAsync();

    [Fact]
    public async Task ATenHourOutage_LogsUnderATenthOfTheLinesAtDebugAndAbove()
    {
        var clock = new SteppingTimeProvider(autoFire: true);
        var log = new ListLogger();
        await using (var reconnector = Dialling(clock, log))
        {
            reconnector.Start();
            await Until(() => clock.Elapsed >= TimeSpan.FromHours(10), TimeSpan.FromSeconds(180));
        }

        var entries = log.Entries.Where(e => RoundEvents.Contains(e.Id.Id) || e.Id.Id == KvmLogEvents.ReconnectStillFailing.Id).ToArray();
        var failures = entries.Where(e => e.Id.Id == KvmLogEvents.ReconnectAttemptFailed.Id).ToArray();
        failures.Length.ShouldBeGreaterThan(1100);

        // Before #16 every line of every round was Debug or above.
        var before = entries.Count(e => RoundEvents.Contains(e.Id.Id));
        var now = entries.Count(e => e.Level >= LogLevel.Debug);
        (now * 10).ShouldBeLessThanOrEqualTo(before, $"{now} line(s) at Debug+ against {before} before");

        // Only the outage's first round is loud: 1010, 1011 and 1012 for
        // each candidate, 1015 and 1016.
        var firstBackoff = Array.FindIndex(entries, e => e.Id.Id == KvmLogEvents.ReconnectBackoff.Id);
        entries.Take(firstBackoff + 1).Select(e => e.Id.Id).ShouldBe(
        [
            KvmLogEvents.ReconnectAttemptStarted.Id,
            KvmLogEvents.ReconnectCandidateProbing.Id,
            KvmLogEvents.ReconnectCandidateRejected.Id,
            KvmLogEvents.ReconnectCandidateProbing.Id,
            KvmLogEvents.ReconnectCandidateRejected.Id,
            KvmLogEvents.ReconnectAttemptFailed.Id,
            KvmLogEvents.ReconnectBackoff.Id,
        ]);
        entries.Take(firstBackoff + 1).ShouldAllBe(e => e.Level >= LogLevel.Debug);
        var loudLater = entries.Skip(firstBackoff + 1)
            .Where(e => e.Id.Id != KvmLogEvents.ReconnectStillFailing.Id && e.Level != LogLevel.Trace)
            .ToArray();
        loudLater.ShouldBeEmpty(string.Join(" | ", loudLater.Take(4).Select(e => $"{e.Id.Id} {e.Level} {e.Message}")));

        // Stacks only in the first round.
        entries.Take(firstBackoff + 1).Count(e => e.Exception is not null).ShouldBe(3);
        entries.Skip(firstBackoff + 1).ShouldAllBe(e => e.Exception == null);
        failures[0].Level.ShouldBe(LogLevel.Warning);
        failures.Count(e => e.Level == LogLevel.Warning).ShouldBe(1);
        failures.Select(e => e.Prop<LegacyConnectFailure>("Reason")).Distinct().ShouldBe([LegacyConnectFailure.Handshake]);

        // A summary every 10 minutes of downtime, each one saying how long
        // and how many rounds so far.
        var summaries = entries.Where(e => e.Id.Id == KvmLogEvents.ReconnectStillFailing.Id).ToArray();
        summaries.Length.ShouldBeGreaterThanOrEqualTo(59);
        for (var i = 0; i < summaries.Length; i++)
        {
            var s = summaries[i];
            s.Level.ShouldBe(LogLevel.Warning);
            var interval = (long)LegacyReconnector.StillFailingInterval.TotalSeconds * (i + 1);
            s.Prop<long>("DownForSeconds").ShouldBeInRange(interval, interval + 30);
            s.Prop<LegacyConnectFailure>("Reason").ShouldBe(LegacyConnectFailure.Handshake);
            s.Prop<string>("Host").ShouldBe("127.0.0.1");
            var failuresSoFar = entries.TakeWhile(e => !ReferenceEquals(e, s)).Count(e => e.Id.Id == KvmLogEvents.ReconnectAttemptFailed.Id);
            s.Prop<int>("Attempt").ShouldBe(failuresSoFar);
        }
    }

    [Fact]
    public async Task AChangedReason_LogsThatRoundsFailureAtWarningWithoutAStack()
    {
        // The name does not resolve for three rounds, then it does and the
        // peer refuses the handshake.
        var lookups = 0;
        var clock = new SteppingTimeProvider(autoFire: true);
        var log = new ListLogger();
        await using (var reconnector = new LegacyReconnector(
            "peer-pc",
            Candidates(_listener.Port),
            compat => ClientCtx with { Compat = compat },
            (_, _) => Task.CompletedTask,
            log,
            new LegacyReconnectorOptions
            {
                Random = () => 0.5,
                TimeProvider = clock,
                Resolver = (_, _) => Interlocked.Increment(ref lookups) <= 3
                    ? Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound))
                    : Task.FromResult(new[] { IPAddress.Loopback }),
            }))
        {
            reconnector.Start();
            await Until(() => log.WithId(KvmLogEvents.ReconnectAttemptFailed.Id).Count >= 6, TimeSpan.FromSeconds(60));
        }

        var failures = log.WithId(KvmLogEvents.ReconnectAttemptFailed.Id).Take(6).ToArray();
        failures.Select(e => e.Prop<LegacyConnectFailure>("Reason")).ShouldBe(
        [
            LegacyConnectFailure.NameResolution, LegacyConnectFailure.NameResolution, LegacyConnectFailure.NameResolution,
            LegacyConnectFailure.Handshake, LegacyConnectFailure.Handshake, LegacyConnectFailure.Handshake,
        ]);
        failures.Select(e => e.Level).ShouldBe(
        [
            LogLevel.Warning, LogLevel.Trace, LogLevel.Trace,
            LogLevel.Warning, LogLevel.Trace, LogLevel.Trace,
        ]);
        failures.Select(e => e.Exception is not null).ShouldBe([true, false, false, false, false, false]);

        // The lookup failure itself follows the round: loud once, then quiet.
        log.WithId(KvmLogEvents.ReconnectResolveFailed.Id).Select(e => e.Level)
            .ShouldBe([LogLevel.Information, LogLevel.Trace, LogLevel.Trace]);
    }

    [Fact]
    public async Task ARoundAfterAWake_LogsAtTheUsualLevelsWithoutStacks_AndTheNextOneIsQuietAgain()
    {
        var clock = new SteppingTimeProvider(autoFire: false);
        var log = new ListLogger();
        await using var reconnector = Dialling(clock, log, TimeSpan.Zero);
        reconnector.Start();
        await Until(() => log.WithId(KvmLogEvents.ReconnectBackoff.Id).Count == 1, TimeSpan.FromSeconds(60));

        reconnector.NotifyNetworkResume();
        await Until(() => log.WithId(KvmLogEvents.ReconnectBackoff.Id).Count == 2, TimeSpan.FromSeconds(60));
        var woken = RoundAfter(log, 1);
        woken.Select(e => (e.Id.Id, e.Level)).ShouldBe(
        [
            (KvmLogEvents.ReconnectAttemptStarted.Id, LogLevel.Information),
            (KvmLogEvents.ReconnectCandidateProbing.Id, LogLevel.Debug),
            (KvmLogEvents.ReconnectCandidateRejected.Id, LogLevel.Debug),
            (KvmLogEvents.ReconnectCandidateProbing.Id, LogLevel.Debug),
            (KvmLogEvents.ReconnectCandidateRejected.Id, LogLevel.Debug),
            (KvmLogEvents.ReconnectAttemptFailed.Id, LogLevel.Warning),
            (KvmLogEvents.ReconnectBackoff.Id, LogLevel.Information),
        ]);
        woken.ShouldAllBe(e => e.Exception == null);
        woken[0].Prop<int>("Attempt").ShouldBe(2);

        // The backoff sleep ends on its own: an ordinary quiet round.
        clock.FirePending();
        await Until(() => log.WithId(KvmLogEvents.ReconnectBackoff.Id).Count == 3, TimeSpan.FromSeconds(60));
        var quiet = RoundAfter(log, 2);
        quiet.Length.ShouldBe(7);
        quiet.ShouldAllBe(e => e.Level == LogLevel.Trace && e.Exception == null);
    }

    [Fact]
    public async Task AConnect_EndsTheOutage_AndTheNextOneStartsOverLoudWithItsOwnSchedule()
    {
        // The peer refuses the handshake while the code is wrong.
        await using var server = new LegacyTcpServer(
            new LegacyPeerContext(new MachineId(0xBBBB2222u), "HOST-B", Code, new SystemClock()),
            new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var wrongCode = 1;
        var clock = new SteppingTimeProvider(autoFire: true);
        var log = new ListLogger();
        await using var reconnector = new LegacyReconnector(
            "127.0.0.1",
            [new LegacyConnectionCandidate(server.LocalEndPoint.Port, MwbCompat.Garage)],
            compat => Volatile.Read(ref wrongCode) == 1
                ? ClientCtx with { Compat = compat, SecurityCode = "FEDCBA0987654321" }
                : ClientCtx with { Compat = compat },
            (_, _) => Task.CompletedTask,
            log,
            new LegacyReconnectorOptions { Random = () => 0.5, TimeProvider = clock });
        reconnector.Start();

        // First outage: past two summaries, so its schedule is well ahead.
        await Until(() => log.WithId(KvmLogEvents.ReconnectStillFailing.Id).Count >= 2, TimeSpan.FromSeconds(60));
        Volatile.Write(ref wrongCode, 0);
        await Until(() => log.WithId(KvmLogEvents.ReconnectConnected.Id).Count == 1, TimeSpan.FromSeconds(60));
        var summariesBefore = log.WithId(KvmLogEvents.ReconnectStillFailing.Id).Count;
        var failuresBefore = log.WithId(KvmLogEvents.ReconnectAttemptFailed.Id).Count;

        // Second outage.
        Volatile.Write(ref wrongCode, 1);
        var session = await server.AcceptedPeers.ReadAsync(TestContext.Current.CancellationToken);
        await session.DisposeAsync();
        await Until(() => log.WithId(KvmLogEvents.ReconnectStillFailing.Id).Count > summariesBefore, TimeSpan.FromSeconds(60));

        var failures = log.WithId(KvmLogEvents.ReconnectAttemptFailed.Id).Skip(failuresBefore).ToArray();
        failures[0].Prop<int>("Attempt").ShouldBe(1);
        failures[0].Level.ShouldBe(LogLevel.Warning);
        failures[0].Exception.ShouldNotBeNull();
        failures[1].Level.ShouldBe(LogLevel.Trace);

        // Its first summary at 10 minutes of its own downtime, not where
        // the first outage's schedule had got to.
        var summary = log.WithId(KvmLogEvents.ReconnectStillFailing.Id)[summariesBefore];
        var interval = (long)LegacyReconnector.StillFailingInterval.TotalSeconds;
        summary.Prop<long>("DownForSeconds").ShouldBeInRange(interval, interval + 30);
    }

    [Fact]
    public async Task AStopThatBreaksTheSocket_IsNotAFailedRound()
    {
        // A dispose tears the session down under the loop; what the round
        // sees is the socket failing, not a cancellation.
        await using var server = new LegacyTcpServer(
            new LegacyPeerContext(new MachineId(0xBBBB2222u), "HOST-B", Code, new SystemClock()),
            new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var log = new ListLogger();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var reconnector = new LegacyReconnector(
            "127.0.0.1",
            server.LocalEndPoint.Port,
            ClientCtx,
            async (_, ct) =>
            {
                connected.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(_ => { }, TaskScheduler.Default);
                throw new IOException("Unable to write data to the transport connection");
            },
            log,
            new LegacyReconnectorOptions { Random = () => 0.5 }))
        {
            reconnector.Start();
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }

        log.WithId(KvmLogEvents.ReconnectAttemptFailed.Id).ShouldBeEmpty();
        log.WithId(KvmLogEvents.ReconnectLoopStopped.Id).Select(e => e.Level).ShouldBe([LogLevel.Information]);
    }

    private LegacyReconnector Dialling(SteppingTimeProvider clock, ListLogger log, TimeSpan? wakeWindow = null) => new(
        "127.0.0.1",
        Candidates(_listener.Port),
        compat => ClientCtx with { Compat = compat },
        (_, _) => Task.CompletedTask,
        log,
        new LegacyReconnectorOptions
        {
            Random = () => 0.5,
            TimeProvider = clock,
            WakeCoalescingWindow = wakeWindow ?? TimeSpan.FromMilliseconds(200),
        });

    // Two compats on one port: a round probes both, as a peer configured
    // for auto-detection does. Their keys are derived once per process.
    private static LegacyConnectionCandidate[] Candidates(int port) =>
    [
        new(port, MwbCompat.Garage),
        new(port, MwbCompat.PowerToys),
    ];

    /// <summary>The lines of the round after the <paramref name="backoffs"/>-th 1016, up to and including its own 1016.</summary>
    private static ListLogger.Entry[] RoundAfter(ListLogger log, int backoffs)
    {
        var round = log.Entries.Where(e => RoundEvents.Contains(e.Id.Id)).ToArray();
        var start = 0;
        for (var seen = 0; seen < backoffs; start++)
        {
            if (round[start].Id.Id == KvmLogEvents.ReconnectBackoff.Id)
            {
                seen++;
            }
        }

        var end = Array.FindIndex(round, start, e => e.Id.Id == KvmLogEvents.ReconnectBackoff.Id);
        return round[start..(end + 1)];
    }

    private static async Task Until(Func<bool> condition, TimeSpan patience)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(patience);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), cts.Token);
        }
    }

    /// <summary>Accepts TCP and hangs up at once: reachable, but no MWB session.</summary>
    private sealed class HangUpListener : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public HangUpListener()
        {
            _listener.Start(backlog: 64);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    client.LingerState = new LingerOption(true, 0);
                }
            });
        }

        public int Port { get; }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            try
            {
                await _acceptLoop;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // Stopped under a pending accept.
            }

            _cts.Dispose();
        }
    }

    /// <summary>
    /// A clock that only moves when a timer is due. With <c>autoFire</c> a
    /// new timer moves the clock to its due time and fires at once, so a
    /// backoff sleep costs no real time; without it, timers wait for
    /// <see cref="FirePending"/>. It starts a day in, so a timestamp left at
    /// zero by mistake reads as a day-long outage.
    /// </summary>
    private sealed class SteppingTimeProvider(bool autoFire) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<SteppingTimer> _pending = [];
        private static readonly long Start = TimeSpan.FromDays(1).Ticks;
        private long _ticks = Start;

        public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref _ticks) - Start);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new SteppingTimer(this, callback, state, dueTime);
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                return timer;
            }

            if (autoFire)
            {
                timer.Fire();
            }
            else
            {
                lock (_gate)
                {
                    _pending.Add(timer);
                }
            }

            return timer;
        }

        public void FirePending()
        {
            SteppingTimer[] due;
            lock (_gate)
            {
                due = [.. _pending];
                _pending.Clear();
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        private void Forget(SteppingTimer timer)
        {
            lock (_gate)
            {
                _pending.Remove(timer);
            }
        }

        private sealed class SteppingTimer(SteppingTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
        {
            private int _disposed;

            public void Fire()
            {
                if (Volatile.Read(ref _disposed) == 1)
                {
                    return;
                }

                Interlocked.Add(ref owner._ticks, dueTime.Ticks);
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        callback(state);
                    }
                });
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => false;

            public void Dispose()
            {
                Interlocked.Exchange(ref _disposed, 1);
                owner.Forget(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
