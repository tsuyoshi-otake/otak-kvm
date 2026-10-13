#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Native.Pairing;
using OtakKvm.Transport.Native.Session;

namespace OtakKvm.Transport.Native.Tests;

/// <summary>
/// #29: the native reconnect loop and the set that follows the pin store,
/// driven with in-memory sessions so every branch is reached on demand.
/// </summary>
public class NativeReconnectorTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static NativeReconnectorOptions Fast(ILinkStatusSink? status = null) => new()
    {
        InitialDelay = TimeSpan.FromMilliseconds(10),
        MaxDelay = TimeSpan.FromMilliseconds(80),
        WakeCoalescingWindow = TimeSpan.FromMilliseconds(5),
        Random = () => 0.5,   // no jitter
        Status = status,
    };

    [Fact]
    public async Task EndedSession_IsDisposedAndRedialled()
    {
        var sessions = new SessionFactory();
        var handedOver = new ConcurrentQueue<IPeer>();
        await using var reconnector = new NativeReconnector(
            "192.0.2.10:15201", sessions.ConnectAsync,
            (peer, _) => { handedOver.Enqueue(peer); return Task.CompletedTask; },
            options: Fast());
        reconnector.Start();

        var first = await sessions.NextAsync();
        await WaitUntilAsync(() => handedOver.Count == 1);
        first.End();

        var second = await sessions.NextAsync();
        await WaitUntilAsync(() => first.Disposed);
        second.ShouldNotBeSameAs(first);
        await WaitUntilAsync(() => handedOver.Count == 2);
        second.Disposed.ShouldBeFalse("the live session stays open");
    }

    [Fact]
    public async Task FailedConnects_AreRetried_AndReportedToTheStatusSink()
    {
        var sessions = new SessionFactory
        {
            FailuresBeforeSuccess = 3,
            Failure = attempt => attempt < 3
                ? new QuicException(QuicError.ConnectionRefused, null, "refused")
                : new TimeoutException("hello"),
        };
        var status = new RecordingSink();
        var log = new DiagnosticLogCapture();
        await using var reconnector = new NativeReconnector(
            "192.0.2.11:15201", sessions.ConnectAsync, (_, _) => Task.CompletedTask, log, Fast(status));
        reconnector.Start();

        await sessions.NextAsync();
        await WaitUntilAsync(() => status.Calls.Contains("Connected"));

        sessions.Attempts.ShouldBe(4);
        status.Calls.Count(c => c == "Failed:Refused").ShouldBe(2);
        status.Calls.Count(c => c == "Failed:Timeout").ShouldBe(1);
        var failed = log.WithId(KvmLogEvents.ReconnectAttemptFailed.Id);
        failed.Count.ShouldBe(3);
        failed[0].Level.ShouldBe(LogLevel.Warning, "the first failed round of an outage is visible");
        failed[1].Level.ShouldBe(LogLevel.Trace, "the same failure again is quiet");
        failed[2].Level.ShouldBe(LogLevel.Warning, "a different failure is visible again");
        failed[2].Prop<LinkErrorKind>("Reason").ShouldBe(LinkErrorKind.Timeout);
        failed[0].Prop<string>("Host").ShouldBe("192.0.2.11:15201");
        failed[0].Prop<LinkErrorKind>("Reason").ShouldBe(LinkErrorKind.Refused);
        var connected = log.WithId(KvmLogEvents.ReconnectConnected.Id).ShouldHaveSingleItem();
        connected.Prop<int>("Attempt").ShouldBe(4);
    }

    [Fact]
    public async Task RejectedHandOver_ClosesTheSessionAndRedials()
    {
        var sessions = new SessionFactory();
        var handOvers = 0;
        await using var reconnector = new NativeReconnector(
            "192.0.2.12:15201", sessions.ConnectAsync,
            (_, _) => Interlocked.Increment(ref handOvers) == 1
                ? throw new InvalidOperationException("peer id already attached")
                : Task.CompletedTask,
            options: Fast());
        reconnector.Start();

        var rejected = await sessions.NextAsync();
        var accepted = await sessions.NextAsync();

        await WaitUntilAsync(() => rejected.Disposed);
        accepted.Disposed.ShouldBeFalse();
        Volatile.Read(ref handOvers).ShouldBe(2);
    }

    [Fact]
    public async Task NotifyNetworkResume_WakesALoopSleepingThroughALongBackoff()
    {
        var sessions = new SessionFactory { FailuresBeforeSuccess = 2 };
        var log = new DiagnosticLogCapture();
        await using var reconnector = new NativeReconnector(
            "192.0.2.13:15201", sessions.ConnectAsync, (_, _) => Task.CompletedTask, log,
            Fast() with { InitialDelay = TimeSpan.FromHours(1), MaxDelay = TimeSpan.FromHours(8) });
        reconnector.Start();

        await WaitUntilAsync(() => log.WithId(KvmLogEvents.ReconnectBackoff.Id).Count == 1);
        sessions.Attempts.ShouldBe(1, "the loop sleeps for an hour after the failure");

        reconnector.NotifyNetworkResume();
        reconnector.NotifyNetworkResume();   // a burst collapses into one round

        await WaitUntilAsync(() => log.WithId(KvmLogEvents.ReconnectBackoff.Id).Count == 2);
        sessions.Attempts.ShouldBe(2);
        var started = log.WithId(KvmLogEvents.ReconnectAttemptStarted.Id);
        started[1].Level.ShouldBe(LogLevel.Information, "the round a wake started is visible");
        var backoffs = log.WithId(KvmLogEvents.ReconnectBackoff.Id);
        backoffs[1].Prop<long>("DelayMs").ShouldBe(backoffs[0].Prop<long>("DelayMs"),
            "the wake started the ladder over instead of doubling to two hours");
        log.WithId(KvmLogEvents.ReconnectWoken.Id).ShouldHaveSingleItem()
            .Prop<string>("Host").ShouldBe("192.0.2.13:15201");

        reconnector.NotifyNetworkResume();
        await sessions.NextAsync();
        sessions.Attempts.ShouldBe(3);
    }

    [Fact]
    public async Task Dispose_ClosesTheLiveSession_AndStopsDialling()
    {
        var sessions = new SessionFactory();
        var log = new DiagnosticLogCapture();
        var reconnector = new NativeReconnector(
            "192.0.2.14:15201", sessions.ConnectAsync, (_, _) => Task.CompletedTask, log, Fast());
        reconnector.Start();
        var live = await sessions.NextAsync();

        await reconnector.DisposeAsync();

        live.Disposed.ShouldBeTrue();
        sessions.Attempts.ShouldBe(1);
        log.WithId(KvmLogEvents.ReconnectLoopStopped.Id).ShouldHaveSingleItem()
            .Prop<string>("Reason").ShouldBe("Cancelled");
        log.WithId(KvmLogEvents.ReconnectAttemptFailed.Id).ShouldBeEmpty("stopping is not a failed round");
        reconnector.NotifyNetworkResume();   // after dispose: no throw
    }

    [Fact]
    public async Task LongOutage_LogsStillFailingSummaries()
    {
        var sessions = new SessionFactory { FailuresBeforeSuccess = int.MaxValue };
        var log = new DiagnosticLogCapture();
        await using var reconnector = new NativeReconnector(
            "192.0.2.15:15201", sessions.ConnectAsync, (_, _) => Task.CompletedTask, log,
            Fast() with { StillFailingInterval = TimeSpan.FromMilliseconds(100) });
        reconnector.Start();

        await WaitUntilAsync(() => log.WithId(KvmLogEvents.ReconnectStillFailing.Id).Count >= 2);

        var summaries = log.WithId(KvmLogEvents.ReconnectStillFailing.Id);
        summaries[0].Level.ShouldBe(LogLevel.Warning);
        summaries[0].Prop<string>("Host").ShouldBe("192.0.2.15:15201");
        summaries[1].Prop<long>("DownForSeconds").ShouldBeGreaterThanOrEqualTo(summaries[0].Prop<long>("DownForSeconds"));
        summaries[1].Prop<int>("Attempt").ShouldBeGreaterThan(summaries[0].Prop<int>("Attempt"));
    }

    [Theory]
    [InlineData(true, 1)]     // a healthy session starts the ladder over
    [InlineData(false, 8)]    // one that dropped at once keeps climbing (10 → 20 → 40 → 80 ms cap)
    public async Task BackoffAfterADrop_DependsOnHowLongTheSessionLasted(bool healthy, int expectedRungs)
    {
        var sessions = new SessionFactory { FailuresBeforeSuccess = 3 };
        var log = new DiagnosticLogCapture();
        await using var reconnector = new NativeReconnector(
            "192.0.2.16:15201", sessions.ConnectAsync, (_, _) => Task.CompletedTask, log,
            Fast() with { HealthySession = healthy ? TimeSpan.Zero : TimeSpan.FromHours(1) });
        reconnector.Start();

        var session = await sessions.NextAsync();
        session.End();
        await WaitUntilAsync(() => log.WithId(KvmLogEvents.ReconnectBackoff.Id).Count == 4);

        var afterDrop = log.WithId(KvmLogEvents.ReconnectBackoff.Id)[3];
        afterDrop.Prop<long>("DelayMs").ShouldBe(10L * expectedRungs);

        await WaitUntilAsync(() => log.WithId(KvmLogEvents.ReconnectAttemptStarted.Id).Count == 5);
        log.WithId(KvmLogEvents.ReconnectAttemptStarted.Id)[4].Prop<int>("Attempt")
            .ShouldBe(1, "a connect ends the outage, so the count starts over");
    }

    public static TheoryData<Exception, LinkErrorKind> Failures => new()
    {
        { new AuthenticationException("pin"), LinkErrorKind.Handshake },
        { new QuicException(QuicError.ConnectionRefused, null, "refused"), LinkErrorKind.Refused },
        { new QuicException(QuicError.ConnectionTimeout, null, "timeout"), LinkErrorKind.Timeout },
        { new QuicException(QuicError.ConnectionIdle, null, "idle"), LinkErrorKind.Timeout },
        { new QuicException(QuicError.ConnectionAborted, 0x0B, "aborted"), LinkErrorKind.Handshake },
        { new QuicException(QuicError.TransportError, null, "transport"), LinkErrorKind.Handshake },
        { new QuicException(QuicError.InternalError, null, "internal"), LinkErrorKind.Other },
        { new SocketException((int)SocketError.ConnectionRefused), LinkErrorKind.Refused },
        { new SocketException((int)SocketError.TimedOut), LinkErrorKind.Timeout },
        { new SocketException((int)SocketError.HostUnreachable), LinkErrorKind.Unreachable },
        { new SocketException((int)SocketError.NetworkUnreachable), LinkErrorKind.Unreachable },
        { new SocketException((int)SocketError.NetworkDown), LinkErrorKind.Unreachable },
        { new SocketException((int)SocketError.AddressNotAvailable), LinkErrorKind.Unreachable },
        { new SocketException((int)SocketError.HostDown), LinkErrorKind.Unreachable },
        { new SocketException((int)SocketError.AccessDenied), LinkErrorKind.Other },
        { new TimeoutException("hello"), LinkErrorKind.Timeout },
        { new InvalidDataException("hello"), LinkErrorKind.Handshake },
        { new InvalidOperationException("other"), LinkErrorKind.Other },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void Classify_MapsEachFailureToTheStageItReached(Exception failure, LinkErrorKind expected) =>
        NativeReconnector.Classify(failure).ShouldBe(expected);

    // ---- NativeReconnectorSet

    [Fact]
    public async Task Sync_DialsOnlyPinsWithAUsableEndpoint_AndRegistersThem()
    {
        var dials = new DialRecorder();
        var registry = new ConnectionStatusRegistry();
        await using var set = new NativeReconnectorSet(dials.ConnectAsync, (_, _) => Task.CompletedTask,
            options: Fast(), registry: registry);

        await set.SyncAsync(
        [
            Pin("aa", "192.0.2.20:15201"),
            Pin("bb", null),                 // joined this host: it dials in
            Pin("cc", "not-an-endpoint"),
            Pin("dd", "192.0.2.21:0"),
            Pin("ee", "[2001:db8::1]:15201"),
        ]);

        set.Fingerprints.Order().ShouldBe(["aa", "ee"]);
        await WaitUntilAsync(() => dials.Endpoints.Count >= 2);
        dials.Endpoints.Select(e => e.ToString()).Order(StringComparer.Ordinal).ShouldBe(["192.0.2.20:15201", "[2001:db8::1]:15201"]);
        registry.Links.Select(l => (l.Target, l.Transport)).OrderBy(l => l.Target, StringComparer.Ordinal).ShouldBe(
            [("192.0.2.20:15201", "Native"), ("[2001:db8::1]:15201", "Native")]);
    }

    [Fact]
    public async Task Sync_RemovedPin_StopsItsLoop_ClosesItsSession_AndUnregistersIt()
    {
        var dials = new DialRecorder();
        var registry = new ConnectionStatusRegistry();
        await using var set = new NativeReconnectorSet(dials.ConnectAsync, (_, _) => Task.CompletedTask,
            options: Fast(), registry: registry);
        await set.SyncAsync([Pin("aa", "192.0.2.22:15201"), Pin("bb", "192.0.2.23:15201")]);
        var sessionA = await dials.SessionFor("192.0.2.22:15201");

        await set.SyncAsync([Pin("bb", "192.0.2.23:15201")]);

        sessionA.Disposed.ShouldBeTrue("unpairing closes the session");
        set.Fingerprints.ShouldBe(["bb"]);
        registry.Links.ShouldHaveSingleItem().Target.ShouldBe("192.0.2.23:15201");
        await Task.Delay(100);
        dials.Endpoints.Count(e => e.ToString() == "192.0.2.22:15201").ShouldBe(1, "the stopped loop dials no more");
    }

    [Fact]
    public async Task Sync_ChangedEndpointOrId_RestartsTheLoop_UnchangedPinKeepsIt()
    {
        var dials = new DialRecorder();
        await using var set = new NativeReconnectorSet(dials.ConnectAsync, (_, _) => Task.CompletedTask, options: Fast());
        await set.SyncAsync([Pin("AA", "192.0.2.24:15201")]);
        var first = await dials.SessionFor("192.0.2.24:15201");

        await set.SyncAsync([Pin("aa", "192.0.2.24:15201")]);   // same pin, fingerprint case differs
        first.Disposed.ShouldBeFalse("an unchanged pin keeps its session");

        await set.SyncAsync([Pin("aa", "192.0.2.25:15201")]);
        first.Disposed.ShouldBeTrue();
        var moved = await dials.SessionFor("192.0.2.25:15201");

        await set.SyncAsync([Pin("aa", "192.0.2.25:15201", id: 0x99)]);
        moved.Disposed.ShouldBeTrue("a pin re-paired as another machine restarts too");

        // The restarted loop dials on its own thread.
        await WaitUntilAsync(() => dials.Endpoints.Count == 3);
    }

    [Fact]
    public async Task WakeAll_WakesEveryLoop()
    {
        var dials = new DialRecorder { Fail = true };
        var log = new DiagnosticLogCapture();
        await using var set = new NativeReconnectorSet(dials.ConnectAsync, (_, _) => Task.CompletedTask, log,
            Fast() with { InitialDelay = TimeSpan.FromHours(1), MaxDelay = TimeSpan.FromHours(1) });
        await set.SyncAsync([Pin("aa", "192.0.2.26:15201"), Pin("bb", "192.0.2.27:15201")]);
        await WaitUntilAsync(() => log.WithId(KvmLogEvents.ReconnectBackoff.Id).Count == 2);

        set.WakeAll();

        await WaitUntilAsync(() => dials.Endpoints.Count == 4);
        log.WithId(KvmLogEvents.ReconnectWoken.Id).Select(e => e.Prop<string>("Host")).Order()
            .ShouldBe(["192.0.2.26:15201", "192.0.2.27:15201"]);
    }

    [Fact]
    public async Task Dispose_StopsEveryLoop_AndRefusesLaterSyncs()
    {
        var dials = new DialRecorder();
        var registry = new ConnectionStatusRegistry();
        var set = new NativeReconnectorSet(dials.ConnectAsync, (_, _) => Task.CompletedTask,
            options: Fast(), registry: registry);
        await set.SyncAsync([Pin("aa", "192.0.2.28:15201")]);
        var session = await dials.SessionFor("192.0.2.28:15201");

        await set.DisposeAsync();

        session.Disposed.ShouldBeTrue();
        registry.Links.ShouldBeEmpty();
        await Should.ThrowAsync<ObjectDisposedException>(() => set.SyncAsync([Pin("aa", "192.0.2.28:15201")]));
    }

    private static PairedPeer Pin(string fingerprint, string? endpoint, uint id = 0x42) =>
        new(id, "peer", fingerprint, 0, endpoint);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, "condition not met in time");
            await Task.Delay(10);
        }
    }

    /// <summary>Hands out <see cref="FakeSession"/>s, failing the first N connects with "refused".</summary>
    private sealed class SessionFactory
    {
        private readonly Channel<FakeSession> _opened = Channel.CreateUnbounded<FakeSession>();
        private int _attempts;

        public int FailuresBeforeSuccess { get; init; }

        /// <summary>The exception attempt N fails with; null fails with "refused".</summary>
        public Func<int, Exception>? Failure { get; init; }

        public int Attempts => Volatile.Read(ref _attempts);

        public Task<IPeer> ConnectAsync(CancellationToken ct)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            if (attempt <= FailuresBeforeSuccess)
            {
                throw Failure?.Invoke(attempt) ?? new QuicException(QuicError.ConnectionRefused, null, "refused");
            }

            var session = new FakeSession();
            _opened.Writer.TryWrite(session);
            return Task.FromResult<IPeer>(session);
        }

        public async Task<FakeSession> NextAsync()
        {
            using var cts = new CancellationTokenSource(Patience);
            return await _opened.Reader.ReadAsync(cts.Token);
        }
    }

    private sealed class DialRecorder
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<FakeSession>> _sessions = new();
        private readonly ConcurrentQueue<IPEndPoint> _endpoints = new();

        public bool Fail { get; init; }

        public IReadOnlyList<IPEndPoint> Endpoints => [.. _endpoints];

        public Task<IPeer> ConnectAsync(PairedPeer pin, IPEndPoint endpoint, CancellationToken ct)
        {
            _endpoints.Enqueue(endpoint);
            if (Fail)
            {
                throw new SocketException((int)SocketError.HostUnreachable);
            }

            var session = new FakeSession();
            _sessions.GetOrAdd(endpoint.ToString(), _ => new(TaskCreationOptions.RunContinuationsAsynchronously))
                .TrySetResult(session);
            return Task.FromResult<IPeer>(session);
        }

        public Task<FakeSession> SessionFor(string endpoint) =>
            _sessions.GetOrAdd(endpoint, _ => new(TaskCreationOptions.RunContinuationsAsynchronously))
                .Task.WaitAsync(Patience);
    }

    private sealed class FakeSession : IPeer
    {
        private readonly Channel<InputEvent> _incoming = Channel.CreateUnbounded<InputEvent>();
        private int _disposed;

        public MachineId Id { get; } = new(0x42u);

        public string DisplayName => "peer";

        public PeerKind Kind => PeerKind.Native;

        public PeerState State => PeerState.Connected;

        public bool Disposed => Volatile.Read(ref _disposed) == 1;

        public ChannelReader<InputEvent> Incoming => _incoming.Reader;

#pragma warning disable CS0067   // never raised by the fake
        public event Action<IPeer, PeerState>? StateChanged;
#pragma warning restore CS0067

        public void End() => _incoming.Writer.TryComplete();

        public ValueTask SendAsync(InputEvent evt, CancellationToken ct) => ValueTask.CompletedTask;

        public Task ReconnectAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Volatile.Write(ref _disposed, 1);
            _incoming.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingSink : ILinkStatusSink
    {
        private readonly ConcurrentQueue<string> _calls = new();

        public IReadOnlyList<string> Calls => [.. _calls];

        public void Resolving() => _calls.Enqueue("Resolving");

        public void Connecting() => _calls.Enqueue("Connecting");

        public void Handshaking() => _calls.Enqueue("Handshaking");

        public void Connected() => _calls.Enqueue("Connected");

        public void Failed(LinkErrorKind kind, string message) => _calls.Enqueue($"Failed:{kind}");

        public void Dropped(string message) => _calls.Enqueue("Dropped");

        public void BackingOff(TimeSpan delay) => _calls.Enqueue("BackingOff");
    }
}
