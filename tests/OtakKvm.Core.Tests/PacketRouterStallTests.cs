using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Core.Tests;

/// <summary>
/// A peer whose send does not complete must not delay the others: the router
/// skips it until the send completes and reports the stall (#20).
/// </summary>
public class PacketRouterStallTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    private static long _timestamp;

    private static MouseMoveEvent Move(MachineId origin, MachineId target) => new()
    {
        Origin = origin,
        Target = target,
        TimestampUnixNs = Interlocked.Increment(ref _timestamp),
        DeltaX = 1,
        DeltaY = 2,
    };

    private static (PacketRouter Router, DiagnosticLogCapture<PacketRouter> Log, DiagnosticManualClock Clock) NewRouter()
    {
        var log = new DiagnosticLogCapture<PacketRouter>();
        var clock = new DiagnosticManualClock();
        var router = new PacketRouter(log, timeProvider: clock) { SelfId = new MachineId(1) };
        return (router, log, clock);
    }

    [Fact]
    public void LocalBroadcast_ReachesTheHealthyPeer_WhileAnotherPeersSendHangs()
    {
        var (router, log, _) = NewRouter();
        using var _r = router;
        var stuck = new GatedPeer(new MachineId(2));
        var healthy = new GatedPeer(new MachineId(3));
        router.AddPeer(stuck);
        router.AddPeer(healthy);
        stuck.HoldNextSend();

        for (var i = 0; i < 3; i++)
        {
            router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None)
                .IsCompletedSuccessfully.ShouldBeTrue();
        }

        healthy.Sent.Count.ShouldBe(3);
        stuck.Sent.Count.ShouldBe(1);
        var counters = router.GetCounters();
        counters.RoutedOut.ShouldBe(3);
        counters.StalledSkipped.ShouldBe(2);
        counters.SendFailures.ShouldBe(0);
        var stalled = log.WithId(KvmLogEvents.PeerSendStalled.Id).ShouldHaveSingleItem();
        stalled.Level.ShouldBe(LogLevel.Warning);
        stalled.Prop<MachineId>("PeerId").ShouldBe(stuck.Id);
        stalled.Prop<PeerKind>("Kind").ShouldBe(PeerKind.Legacy);
        stalled.Prop<string>("Type").ShouldBe(nameof(MouseMoveEvent));
        log.WithId(KvmLogEvents.PeerSendResumed.Id).ShouldBeEmpty();
    }

    [Fact]
    public void TargetedEvent_ToAHungPeer_IsSkippedWithoutWaiting()
    {
        var (router, _, _) = NewRouter();
        using var _r = router;
        var stuck = new GatedPeer(new MachineId(2));
        router.AddPeer(stuck);
        stuck.HoldNextSend();

        router.DispatchLocalAsync(Move(router.SelfId, stuck.Id), CancellationToken.None)
            .IsCompletedSuccessfully.ShouldBeTrue();
        router.DispatchLocalAsync(Move(router.SelfId, stuck.Id), CancellationToken.None)
            .IsCompletedSuccessfully.ShouldBeTrue();

        stuck.Sent.Count.ShouldBe(1);
        router.GetCounters().StalledSkipped.ShouldBe(1);
    }

    [Fact]
    public async Task HungPeer_GetsEventsAgain_OnceTheSendCompletes()
    {
        var (router, log, clock) = NewRouter();
        using var _r = router;
        var stuck = new GatedPeer(new MachineId(2));
        router.AddPeer(stuck);
        var gate = stuck.HoldNextSend();
        var first = Move(router.SelfId, MachineId.None);
        await router.DispatchLocalAsync(first, CancellationToken.None);
        await router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None);
        await router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None);

        clock.Advance(TimeSpan.FromMilliseconds(1500));
        gate.SetResult();
        await WaitUntilAsync(() => log.WithId(KvmLogEvents.PeerSendResumed.Id).Count == 1);

        var resumed = log.WithId(KvmLogEvents.PeerSendResumed.Id).ShouldHaveSingleItem();
        resumed.Level.ShouldBe(LogLevel.Information);
        resumed.Prop<MachineId>("PeerId").ShouldBe(stuck.Id);
        resumed.Prop<long>("StalledMs").ShouldBe(1500);
        resumed.Prop<long>("Skipped").ShouldBe(2);
        router.GetCounters().RoutedOut.ShouldBe(1);

        var next = Move(router.SelfId, MachineId.None);
        await router.DispatchLocalAsync(next, CancellationToken.None);

        // The router numbers local events, so compare by timestamp.
        stuck.Sent.Select(e => e.TimestampUnixNs).ShouldBe([first.TimestampUnixNs, next.TimestampUnixNs]);
        router.GetCounters().RoutedOut.ShouldBe(2);
        router.GetCounters().StalledSkipped.ShouldBe(2);
        log.WithId(KvmLogEvents.PeerSendStalled.Id).Count.ShouldBe(1);
    }

    [Fact]
    public async Task HungSend_ThatFails_IsASendFailure_AndEndsTheStall()
    {
        var (router, log, _) = NewRouter();
        using var _r = router;
        var stuck = new GatedPeer(new MachineId(2));
        router.AddPeer(stuck);
        var gate = stuck.HoldNextSend();
        await router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None);

        gate.SetException(new IOException("pipe broken"));
        await WaitUntilAsync(() => log.WithId(KvmLogEvents.PeerSendResumed.Id).Count == 1);

        router.GetCounters().SendFailures.ShouldBe(1);
        router.GetCounters().RoutedOut.ShouldBe(0);
        log.WithId(KvmLogEvents.SendFailed.Id).ShouldHaveSingleItem().Exception.ShouldBeOfType<IOException>();
        await router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None);
        stuck.Sent.Count.ShouldBe(2);
    }

    [Fact]
    public async Task HungSend_ThatIsCanceled_IsNotAFailure_AndEndsTheStall()
    {
        var (router, log, _) = NewRouter();
        using var _r = router;
        var stuck = new GatedPeer(new MachineId(2));
        router.AddPeer(stuck);
        var gate = stuck.HoldNextSend();
        await router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None);

        gate.SetCanceled();
        await WaitUntilAsync(() => log.WithId(KvmLogEvents.PeerSendResumed.Id).Count == 1);

        router.GetCounters().SendFailures.ShouldBe(0);
        log.WithId(KvmLogEvents.SendFailed.Id).ShouldBeEmpty();
    }

    [Fact]
    public void SendThatFailsAtOnce_IsASendFailure_NotAStall()
    {
        // A session that has ended returns an already-faulted task (QuicPeer, LegacyPeer).
        var (router, log, _) = NewRouter();
        using var _r = router;
        var closed = new GatedPeer(new MachineId(2)) { FailWith = new ChannelClosedException() };
        router.AddPeer(closed);

        router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), CancellationToken.None)
            .IsCompletedSuccessfully.ShouldBeTrue();

        router.GetCounters().SendFailures.ShouldBe(1);
        router.GetCounters().RoutedOut.ShouldBe(0);
        log.WithId(KvmLogEvents.SendFailed.Id).ShouldHaveSingleItem().Exception.ShouldBeOfType<ChannelClosedException>();
        log.WithId(KvmLogEvents.PeerSendStalled.Id).ShouldBeEmpty();
    }

    [Fact]
    public void RemoteForwarding_ReachesTheHealthyPeer_WhileAnotherPeersSendHangs()
    {
        var (router, _, _) = NewRouter();
        using var _r = router;
        var source = new GatedPeer(new MachineId(2));
        var stuck = new GatedPeer(new MachineId(3));
        var healthy = new GatedPeer(new MachineId(4));
        router.AddPeer(source);
        router.AddPeer(stuck);
        router.AddPeer(healthy);
        stuck.HoldNextSend();

        for (var i = 0; i < 3; i++)
        {
            router.DispatchRemoteAsync(source, Move(source.Id, MachineId.None), CancellationToken.None)
                .IsCompletedSuccessfully.ShouldBeTrue();
        }

        healthy.Sent.Count.ShouldBe(3);
        source.Sent.ShouldBeEmpty();
        stuck.Sent.Count.ShouldBe(1);
        router.GetCounters().StalledSkipped.ShouldBe(2);
    }

    [Fact]
    public void RemoteEvent_AddressedToAHungPeer_IsSkippedWithoutWaiting()
    {
        var (router, _, _) = NewRouter();
        using var _r = router;
        var source = new GatedPeer(new MachineId(2));
        var stuck = new GatedPeer(new MachineId(3));
        router.AddPeer(source);
        router.AddPeer(stuck);
        stuck.HoldNextSend();

        router.DispatchRemoteAsync(source, Move(source.Id, stuck.Id), CancellationToken.None)
            .IsCompletedSuccessfully.ShouldBeTrue();
        router.DispatchRemoteAsync(source, Move(source.Id, stuck.Id), CancellationToken.None)
            .IsCompletedSuccessfully.ShouldBeTrue();

        stuck.Sent.Count.ShouldBe(1);
        router.GetCounters().StalledSkipped.ShouldBe(1);
    }

    [Fact]
    public void Dispatch_WithACanceledToken_SendsNothing()
    {
        var (router, _, _) = NewRouter();
        using var _r = router;
        var peer = new GatedPeer(new MachineId(2));
        router.AddPeer(peer);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        router.DispatchLocalAsync(Move(router.SelfId, MachineId.None), cts.Token).IsCanceled.ShouldBeTrue();
        router.DispatchRemoteAsync(peer, Move(peer.Id, MachineId.None), cts.Token).IsCanceled.ShouldBeTrue();

        peer.Sent.ShouldBeEmpty();
        router.GetCounters().RoutedIn.ShouldBe(0);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (!condition())
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, "condition not met in time");
            await Task.Delay(10);
        }
    }

    /// <summary>Completes sends at once unless <see cref="HoldNextSend"/> was called.</summary>
    private sealed class GatedPeer(MachineId id) : IPeer
    {
        private readonly Channel<InputEvent> _in = Channel.CreateUnbounded<InputEvent>();
        private TaskCompletionSource? _held;

        public MachineId Id { get; } = id;

        public string DisplayName => Id.ToString();

        public PeerKind Kind => PeerKind.Legacy;

        public PeerState State => PeerState.Connected;

        public List<InputEvent> Sent { get; } = [];

        public Exception? FailWith { get; init; }

        public event Action<IPeer, PeerState>? StateChanged
        {
            add { }
            remove { }
        }

        public ChannelReader<InputEvent> Incoming => _in.Reader;

        // Continuations run asynchronously, as they would after a real write.
        public TaskCompletionSource HoldNextSend() =>
            _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask SendAsync(InputEvent evt, CancellationToken ct)
        {
            Sent.Add(evt);
            if (FailWith is not null)
            {
                return ValueTask.FromException(FailWith);
            }

            var held = _held;
            _held = null;
            return held is null ? ValueTask.CompletedTask : new ValueTask(held.Task);
        }

        public Task ReconnectAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
