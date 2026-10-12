using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Core.Tests;

/// <summary>
/// What the router counts and logs: counters, rate-limited failure and drop
/// lines, the "no per-event logging on the happy path" rule.
/// </summary>
public class PacketRouterDiagnosticsTests
{
    private static readonly TimeSpan LogWindow = TimeSpan.FromSeconds(30);

    private static long _timestamp;

    private static MouseMoveEvent Move(MachineId origin, MachineId target) => new()
    {
        Origin = origin,
        Target = target,
        TimestampUnixNs = Interlocked.Increment(ref _timestamp),
        DeltaX = 1,
        DeltaY = 2,
    };

    private static (PacketRouter Router, DiagnosticLogCapture<PacketRouter> Log, DiagnosticManualClock Clock) NewRouter(
        LogLevel level = LogLevel.Trace)
    {
        var log = new DiagnosticLogCapture<PacketRouter>(level);
        var clock = new DiagnosticManualClock();
        var router = new PacketRouter(log, logWindow: LogWindow, timeProvider: clock)
        {
            SelfId = new MachineId(1),
        };
        return (router, log, clock);
    }

    [Fact]
    public async Task Counters_FollowLocalAndRemoteRouting()
    {
        var (router, _, _) = NewRouter();
        using var _r = router;
        var a = new StubPeer(new MachineId(2));
        var b = new StubPeer(new MachineId(3));
        router.AddPeer(a);
        router.AddPeer(b);

        await router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None);
        await router.DispatchRemoteAsync(a, Move(a.Id, MachineId.None), CancellationToken.None);

        router.GetCounters().ShouldBe(new RouterCounters(
            RoutedIn: 1,
            RoutedLocal: 1,
            RoutedOut: 3,
            EchoDropped: 0,
            UnknownTargetDropped: 0,
            DeliveredLocal: 0,
            DeliveryFailures: 0,
            SendFailures: 0));
    }

    [Fact]
    public async Task HappyPath_WritesNoLogLinesPerEvent()
    {
        var (router, log, _) = NewRouter();
        using var _r = router;
        var a = new StubPeer(new MachineId(2));
        router.AddPeer(a);
        var registered = log.Entries.Count;

        for (var i = 0; i < 200; i++)
        {
            await router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None);
        }

        log.Entries.Count.ShouldBe(registered);
    }

    [Fact]
    public async Task EchoDrops_AreCountedAndLoggedOncePerWindowAtDebug()
    {
        var (router, log, clock) = NewRouter();
        using var _r = router;
        var a = new StubPeer(new MachineId(2));
        router.AddPeer(a);
        var evt = Move(a.Id, MachineId.None);
        await router.DispatchRemoteAsync(a, evt, CancellationToken.None);

        for (var i = 0; i < 10; i++)
        {
            await router.DispatchRemoteAsync(a, evt, CancellationToken.None);
        }

        router.GetCounters().EchoDropped.ShouldBe(10);
        var emitted = log.WithId(KvmLogEvents.RoutingDrop.Id);
        emitted.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Debug);
        emitted[0].Prop<long>("Suppressed").ShouldBe(0);

        clock.Advance(LogWindow);
        await router.DispatchRemoteAsync(a, evt, CancellationToken.None);

        var second = log.WithId(KvmLogEvents.RoutingDrop.Id).Last();
        second.Prop<long>("Suppressed").ShouldBe(9);
    }

    [Fact]
    public async Task UnknownTarget_IsCountedAndNamedInTheDropLine()
    {
        var (router, log, _) = NewRouter();
        using var _r = router;
        var missing = new MachineId(0x99);

        await router.DispatchLocalAsync(Move(router.SelfId, missing), CancellationToken.None);

        router.GetCounters().UnknownTargetDropped.ShouldBe(1);
        var drop = log.WithId(KvmLogEvents.RoutingDrop.Id).ShouldHaveSingleItem();
        drop.Prop<object>("Reason").ToString().ShouldBe("UnknownTarget");
        drop.Prop<MachineId>("Target").ShouldBe(missing);
    }

    [Fact]
    public async Task PerEventDropTrace_IsOnlyWrittenWhenTraceIsEnabled()
    {
        var (quiet, quietLog, _) = NewRouter(LogLevel.Debug);
        using var _q = quiet;
        var (loud, loudLog, _) = NewRouter(LogLevel.Trace);
        using var _l = loud;

        await quiet.DispatchLocalAsync(Move(quiet.SelfId, new MachineId(0x99)), CancellationToken.None);
        await loud.DispatchLocalAsync(Move(loud.SelfId, new MachineId(0x99)), CancellationToken.None);

        quietLog.WithId(KvmLogEvents.RoutingDropTrace.Id).ShouldBeEmpty();
        loudLog.WithId(KvmLogEvents.RoutingDropTrace.Id).ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Trace);
    }

    [Fact]
    public async Task SendFailure_IsCountedLoggedOncePerWindowAndDoesNotStopTheBroadcast()
    {
        var (router, log, _) = NewRouter();
        using var _r = router;
        var broken = new StubPeer(new MachineId(2)) { SendFails = true };
        var healthy = new StubPeer(new MachineId(3));
        router.AddPeer(broken);
        router.AddPeer(healthy);

        for (var i = 0; i < 5; i++)
        {
            await router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None);
        }

        healthy.Sent.Count.ShouldBe(5);
        router.GetCounters().SendFailures.ShouldBe(5);
        var failure = log.WithId(KvmLogEvents.SendFailed.Id).ShouldHaveSingleItem();
        failure.Level.ShouldBe(LogLevel.Warning);
        failure.Prop<MachineId>("PeerId").ShouldBe(broken.Id);
        failure.Prop<string>("Type").ShouldBe(nameof(MouseMoveEvent));
        failure.Exception.ShouldBeOfType<IOException>();
    }

    [Fact]
    public async Task FlushSuppressedLogs_Force_ReportsTheSwallowedSendFailures()
    {
        var (router, log, _) = NewRouter();
        using var _r = router;
        var broken = new StubPeer(new MachineId(2)) { SendFails = true };
        router.AddPeer(broken);
        for (var i = 0; i < 5; i++)
        {
            await router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None);
        }

        router.FlushSuppressedLogs();
        log.WithId(KvmLogEvents.SendFailuresSuppressed.Id).ShouldBeEmpty();

        router.FlushSuppressedLogs(force: true);

        var summary = log.WithId(KvmLogEvents.SendFailuresSuppressed.Id).ShouldHaveSingleItem();
        summary.Prop<long>("Suppressed").ShouldBe(4);
        summary.Prop<MachineId>("PeerId").ShouldBe(broken.Id);
    }

    [Fact]
    public async Task FlushSuppressedLogs_WithoutForce_WaitsForTheWindow()
    {
        var (router, log, clock) = NewRouter();
        using var _r = router;
        var broken = new StubPeer(new MachineId(2)) { SendFails = true };
        router.AddPeer(broken);
        await router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None);
        await router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None);

        clock.Advance(LogWindow);
        router.FlushSuppressedLogs();

        log.WithId(KvmLogEvents.SendFailuresSuppressed.Id).ShouldHaveSingleItem()
            .Prop<long>("Suppressed").ShouldBe(1);
    }

    [Fact]
    public async Task RemovingAPeer_ReportsItsPendingFailuresBeforeForgettingThem()
    {
        var (router, log, _) = NewRouter();
        using var _r = router;
        var broken = new StubPeer(new MachineId(2)) { SendFails = true };
        router.AddPeer(broken);
        for (var i = 0; i < 3; i++)
        {
            await router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None);
        }

        router.RemovePeer(broken).ShouldBeTrue();

        log.WithId(KvmLogEvents.SendFailuresSuppressed.Id).ShouldHaveSingleItem()
            .Prop<long>("Suppressed").ShouldBe(2);
    }

    [Fact]
    public async Task LocalDeliveryFailure_IsCountedAndLoggedWithoutBreakingRouting()
    {
        var (router, log, _) = NewRouter();
        using var _r = router;
        var a = new StubPeer(new MachineId(2));
        router.AddPeer(a);
        router.DeliverLocal = (_, _) => throw new InvalidOperationException("injection failed");

        await router.DispatchRemoteAsync(a, Move(a.Id, router.SelfId), CancellationToken.None);

        router.GetCounters().DeliveryFailures.ShouldBe(1);
        router.GetCounters().DeliveredLocal.ShouldBe(0);
        var failure = log.WithId(KvmLogEvents.LocalDeliveryFailed.Id).ShouldHaveSingleItem();
        failure.Level.ShouldBe(LogLevel.Warning);
        failure.Prop<MachineId>("PeerId").ShouldBe(a.Id);
    }

    [Fact]
    public void AddPeer_LogsRegistrationWithIdAndKind()
    {
        var (router, log, _) = NewRouter();
        using var _r = router;

        router.AddPeer(new StubPeer(new MachineId(0x2A)));

        var line = log.WithId(KvmLogEvents.PeerRegistered.Id).ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Information);
        line.Prop<MachineId>("PeerId").ShouldBe(new MachineId(0x2A));
        line.Prop<PeerKind>("Kind").ShouldBe(PeerKind.Native);
    }

    private sealed class StubPeer(MachineId id) : IPeer
    {
        private readonly Channel<InputEvent> _in = Channel.CreateUnbounded<InputEvent>();

        public MachineId Id { get; } = id;

        public string DisplayName => Id.ToString();

        public PeerKind Kind => PeerKind.Native;

        public PeerState State => PeerState.Connected;

        public bool SendFails { get; set; }

        public List<InputEvent> Sent { get; } = [];

        public event Action<IPeer, PeerState>? StateChanged
        {
            add { }
            remove { }
        }

        public ChannelReader<InputEvent> Incoming => _in.Reader;

        public ValueTask SendAsync(InputEvent evt, CancellationToken ct)
        {
            if (SendFails)
            {
                throw new IOException("pipe broken");
            }

            Sent.Add(evt);
            return ValueTask.CompletedTask;
        }

        public Task ReconnectAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
