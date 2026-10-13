using System.Threading.Channels;
using OtakKvm.Bridge;
using OtakKvm.Core;

namespace OtakKvm.Bridge.Tests;

public class BridgeServiceTests
{
    [Fact]
    public async Task AttachedPeer_ForwardsIncomingEventsToSiblingPeers()
    {
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);

        var peerA = new FakePeer(new MachineId(0x1u), "A", PeerKind.Native);
        var peerB = new FakePeer(new MachineId(0x2u), "B", PeerKind.Legacy);
        bridge.AttachPeer(peerA);
        bridge.AttachPeer(peerB);

        // Event arriving on A (broadcast) should reach B — classic bridge.
        peerA.PushIncoming(new MouseMoveEvent
        {
            Origin = new MachineId(0x1u),
            Target = MachineId.None,
            TimestampUnixNs = 1_000_000_000L,
            DeltaX = 0, DeltaY = 0, Absolute = true,
            VirtualX = 10000, VirtualY = 20000,
        });

        var forwarded = await peerB.WaitForSendAsync(TimeSpan.FromSeconds(2));
        var m = forwarded.ShouldBeOfType<MouseMoveEvent>();
        m.VirtualX.ShouldBe(10000);
        m.Origin.Value.ShouldBe(0x1u);
    }

    [Fact]
    public async Task LoopingEventFromSameOrigin_IsDroppedByRouter()
    {
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);

        var peerA = new FakePeer(new MachineId(0x1u), "A", PeerKind.Native);
        var peerB = new FakePeer(new MachineId(0x2u), "B", PeerKind.Legacy);
        bridge.AttachPeer(peerA);
        bridge.AttachPeer(peerB);

        var evt = new PeerHeartbeatEvent
        {
            Origin = new MachineId(0x1u),
            Target = MachineId.None,
            TimestampUnixNs = 42_000_000_000L,
        };
        peerA.PushIncoming(evt);
        await peerB.WaitForSendAsync(TimeSpan.FromSeconds(2));

        // Simulate B echoing the event back (same origin + timestamp).
        // OriginCache must drop it before forwarding to A again.
        peerB.PushIncoming(evt);

        // Give the bridge a tick to process, then confirm A never received
        // the looped event.
        await Task.Delay(250);
        peerA.SentCount.ShouldBe(0);
    }

    [Fact]
    public async Task DetachedPeer_IsRemovedFromRouter()
    {
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);

        var peer = new FakePeer(new MachineId(0x7u), "X", PeerKind.Native);
        bridge.AttachPeer(peer);
        router.Peers.Count.ShouldBe(1);

        await bridge.DetachPeerAsync(peer.Id);
        router.Peers.Count.ShouldBe(0);
    }

    [Fact]
    public async Task AttachingSamePeerTwice_Throws()
    {
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);

        var peer = new FakePeer(new MachineId(0x7u), "X", PeerKind.Native);
        bridge.AttachPeer(peer);
        Should.Throw<InvalidOperationException>(() => bridge.AttachPeer(peer));
    }

    [Fact]
    public async Task PeerWhoseIncomingCompletes_IsAutoDetachedFromRouter()
    {
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);
        var detached = new TaskCompletionSource<IPeer>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.PeerDetached += p => detached.TrySetResult(p);

        var peer = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(peer);

        peer.Drop();

        (await detached.Task.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeSameAs(peer);
        router.Peers.Count.ShouldBe(0);
        router.HasPeer(peer.Id).ShouldBeFalse();
    }

    [Fact]
    public async Task AfterAutoDetach_SameIdCanReattach()
    {
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.PeerDetached += _ => detached.TrySetResult();

        var first = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(first);
        first.Drop();
        await detached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(second);
        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(second);
    }

    [Fact]
    public async Task AttachPeer_ReplacesStalePeerWithSameId()
    {
        // Reconnect race: the transport already marked the old session Lost
        // but its pump has not observed channel completion yet.
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);

        var stale = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(stale);
        stale.MarkLost();

        var fresh = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(fresh);

        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(fresh);

        // The stale session's late completion must not evict the fresh one.
        stale.Drop();
        await Task.Delay(250);
        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(fresh);
    }

    [Fact]
    public async Task AttachPeer_SecondLiveSessionWithSameId_BecomesTheStandby()
    {
        // MWB keeps two connections to each peer, the one it dialled and the
        // one it accepted (#46). A live session is never replaced: the second
        // one waits as the standby and the first keeps routing (C_BR_3).
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);

        var live = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(live);

        var standby = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(standby, disposeOnDetach: true);

        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(live);
        live.Disposed.IsCompleted.ShouldBeFalse();
        standby.Disposed.IsCompleted.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => bridge.AttachPeer(standby));
    }

    [Fact]
    public async Task AttachPeer_ThirdLiveSessionWithSameId_IsRefused()
    {
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);
        var primary = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(primary);
        bridge.AttachPeer(new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy));

        var third = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        Should.Throw<InvalidOperationException>(() => bridge.AttachPeer(third));

        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(primary);
        third.Disposed.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task TheSameEventOnBothSessions_IsDeliveredOnce()
    {
        // MWB writes every packet, with one Id, to both connections; the
        // Legacy timestamp is the receive time, so the router's loop guard
        // does not see the second copy as a repeat.
        using var router = new PacketRouter();
        var delivered = DeliveriesOf(router);
        await using var bridge = new BridgeService(router);
        var primary = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        var standby = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(primary);
        bridge.AttachPeer(standby);

        primary.PushIncoming(Key(sequence: 100, receivedAt: 1));
        standby.PushIncoming(Key(sequence: 100, receivedAt: 2));
        standby.PushIncoming(Key(sequence: 101, receivedAt: 3));
        primary.PushIncoming(Key(sequence: 101, receivedAt: 4));

        await WaitUntilAsync(() => delivered.Count >= 2);
        await Task.Delay(250);
        delivered.Select(d => d.Event.Sequence).Order().ShouldBe([100L, 101L]);
    }

    [Fact]
    public async Task AnEventOnlyTheStandbyCarries_IsDelivered_AsComingFromThePrimary()
    {
        // Another otak-kvm sends on one of the two connections only, and it
        // may not be the one this host made primary. Held keys are tracked
        // per session, so both sessions' input is attributed to the primary.
        using var router = new PacketRouter();
        var delivered = DeliveriesOf(router);
        await using var bridge = new BridgeService(router);
        var primary = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        var standby = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(primary);
        bridge.AttachPeer(standby);

        standby.PushIncoming(Key(sequence: 5, receivedAt: 1));

        await WaitUntilAsync(() => delivered.Count == 1);
        var (source, evt) = delivered.ShouldHaveSingleItem();
        source.ShouldBeSameAs(primary);
        evt.Sequence.ShouldBe(5);
    }

    [Fact]
    public async Task PrimaryLoss_PromotesTheStandby_BeforePeerDetached()
    {
        // PeerDetached handlers hand input back to this machine when no
        // session with the id is left; the standby must already be routable.
        using var router = new PacketRouter();
        var delivered = DeliveriesOf(router);
        await using var bridge = new BridgeService(router);
        var primary = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        var standby = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(primary);
        bridge.AttachPeer(standby);
        var seenByHandler = new TaskCompletionSource<(IPeer Detached, IPeer? Registered)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.PeerDetached += p => seenByHandler.TrySetResult((p, router.Peers.SingleOrDefault()));

        primary.Drop();

        var (detached, registered) = await seenByHandler.Task.WaitAsync(TimeSpan.FromSeconds(5));
        detached.ShouldBeSameAs(primary);
        registered.ShouldBeSameAs(standby);
        router.HasPeer(new MachineId(0x7u)).ShouldBeTrue();

        standby.PushIncoming(Key(sequence: 9, receivedAt: 1));
        await WaitUntilAsync(() => delivered.Count == 1);
        delivered.ShouldHaveSingleItem().Source.ShouldBeSameAs(standby);
    }

    [Fact]
    public async Task PeerDetached_ForAPromotedPrimary_WaitsForTheDeliveryInProgress()
    {
        // A key the standby delivered as coming from the old primary must be
        // recorded before the old primary's held keys are released, or it
        // stays down.
        using var router = new PacketRouter();
        using var inSink = new ManualResetEventSlim();
        using var releaseSink = new ManualResetEventSlim();
        var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
        router.DeliverLocal = (source, _) =>
        {
            inSink.Set();
            releaseSink.Wait(TimeSpan.FromSeconds(5));
            order.Enqueue("delivered");
        };
        await using var bridge = new BridgeService(router);
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.PeerDetached += _ =>
        {
            order.Enqueue("detached");
            detached.TrySetResult();
        };
        var primary = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        var standby = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(primary);
        bridge.AttachPeer(standby);

        standby.PushIncoming(Key(sequence: 1, receivedAt: 1));
        inSink.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
        primary.Drop();
        await Task.Delay(250);
        detached.Task.IsCompleted.ShouldBeFalse();

        releaseSink.Set();
        await detached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        order.ShouldBe(["delivered", "detached"]);
    }

    [Fact]
    public async Task StandbyLoss_KeepsThePrimary_AndRaisesNoPeerDetached()
    {
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);
        var detachedCount = 0;
        bridge.PeerDetached += _ => Interlocked.Increment(ref detachedCount);
        var primary = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        var standby = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(primary);
        bridge.AttachPeer(standby, disposeOnDetach: true);

        standby.Drop();

        await standby.Disposed.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(primary);
        Volatile.Read(ref detachedCount).ShouldBe(0);

        // A new second session can take the free standby place.
        bridge.AttachPeer(new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy));
    }

    [Fact]
    public async Task ANewSession_ReplacesALostPrimary_ByPromotingTheLiveStandby()
    {
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);
        var primary = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        var standby = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(primary);
        bridge.AttachPeer(standby);
        primary.MarkLost();

        var fresh = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(fresh);

        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(standby);
        primary.Drop();
        await Task.Delay(250);
        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(standby);

        // fresh is the standby now: losing standby promotes it.
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.PeerDetached += _ => detached.TrySetResult();
        standby.Drop();
        await detached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(fresh);
    }

    [Fact]
    public async Task ANewSession_ReplacesALostStandby()
    {
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);
        var primary = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        var standby = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(primary);
        bridge.AttachPeer(standby, disposeOnDetach: true);
        standby.MarkLost();

        var fresh = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(fresh);

        await standby.Disposed.WaitAsync(TimeSpan.FromSeconds(5));
        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(primary);
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.PeerDetached += _ => detached.TrySetResult();
        primary.Drop();
        await detached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(fresh);
    }

    [Fact]
    public async Task Shutdown_DisposesAnOwnedStandby()
    {
        using var router = new PacketRouter();
        var bridge = new BridgeService(router);
        bridge.AttachPeer(new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy));
        var standby = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(standby, disposeOnDetach: true);

        await bridge.DisposeAsync();

        await standby.Disposed.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ASingleSession_DeliversRepeatedSequences()
    {
        // Only sessions that overlap are checked for copies: one Native
        // session may carry an origin that restarted its numbering.
        using var router = new PacketRouter();
        var delivered = DeliveriesOf(router);
        await using var bridge = new BridgeService(router);
        var only = new FakePeer(new MachineId(0x7u), "X", PeerKind.Native);
        bridge.AttachPeer(only);

        only.PushIncoming(Key(sequence: 3, receivedAt: 1));
        only.PushIncoming(Key(sequence: 3, receivedAt: 2));

        await WaitUntilAsync(() => delivered.Count == 2);
    }

    private static KeyEvent Key(long sequence, long receivedAt) => new()
    {
        Origin = new MachineId(0x7u),
        Target = MachineId.None,
        TimestampUnixNs = receivedAt * 1_000_000L,
        Sequence = sequence,
        VirtualKey = 0x41,
        ScanCode = 0x1E,
        State = KeyState.Down,
    };

    private static System.Collections.Concurrent.ConcurrentQueue<(IPeer Source, InputEvent Event)> DeliveriesOf(PacketRouter router)
    {
        var delivered = new System.Collections.Concurrent.ConcurrentQueue<(IPeer Source, InputEvent Event)>();
        router.DeliverLocal = (source, evt) => delivered.Enqueue((source, evt));
        return delivered;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, cts.Token);
        }
    }

    [Fact]
    public async Task OwnedPeer_IsDisposedOnAutoDetach()
    {
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.PeerDetached += _ => detached.TrySetResult();

        var owned = new FakePeer(new MachineId(0x8u), "Y", PeerKind.Legacy);
        bridge.AttachPeer(owned, disposeOnDetach: true);
        owned.Drop();
        await detached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await owned.Disposed.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task UnownedPeer_IsNotDisposedOnAutoDetach()
    {
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.PeerDetached += _ => detached.TrySetResult();

        var borrowed = new FakePeer(new MachineId(0x9u), "Z", PeerKind.Legacy);
        bridge.AttachPeer(borrowed);
        borrowed.Drop();
        await detached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        borrowed.Disposed.IsCompleted.ShouldBeFalse();
    }

    private sealed class FakePeer : IPeer
    {
        private readonly Channel<InputEvent> _incoming =
            Channel.CreateUnbounded<InputEvent>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true,
            });
        private readonly Channel<InputEvent> _sent =
            Channel.CreateUnbounded<InputEvent>(new UnboundedChannelOptions
            {
                SingleReader = false,
                SingleWriter = true,
            });
        private readonly TaskCompletionSource _disposed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sentCount;

        public FakePeer(MachineId id, string name, PeerKind kind)
        {
            Id = id;
            DisplayName = name;
            Kind = kind;
            State = PeerState.Connected;
        }

        public MachineId Id { get; }
        public string DisplayName { get; }
        public PeerKind Kind { get; }
        public PeerState State { get; private set; }
        public event Action<IPeer, PeerState>? StateChanged;

        public ChannelReader<InputEvent> Incoming => _incoming.Reader;

        public int SentCount => _sentCount;

        public Task Disposed => _disposed.Task;

        public void PushIncoming(InputEvent evt) => _incoming.Writer.TryWrite(evt);

        /// <summary>Transport noticed the drop but has not closed the channel yet.</summary>
        public void MarkLost()
        {
            State = PeerState.Lost;
            StateChanged?.Invoke(this, State);
        }

        /// <summary>Connection lost: what LegacyPeer / QuicPeer do on a dead socket.</summary>
        public void Drop()
        {
            MarkLost();
            _incoming.Writer.TryComplete();
        }

        public async Task<InputEvent> WaitForSendAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            return await _sent.Reader.ReadAsync(cts.Token);
        }

        public ValueTask SendAsync(InputEvent evt, CancellationToken ct)
        {
            Interlocked.Increment(ref _sentCount);
            _sent.Writer.TryWrite(evt);
            return ValueTask.CompletedTask;
        }

        public Task ReconnectAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            _incoming.Writer.TryComplete();
            _sent.Writer.TryComplete();
            State = PeerState.Lost;
            StateChanged?.Invoke(this, State);
            _disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
