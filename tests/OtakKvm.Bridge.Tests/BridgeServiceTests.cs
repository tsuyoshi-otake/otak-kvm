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
    public async Task AttachPeer_LiveSessionWithSameId_IsNotReplaced()
    {
        // Only a Lost session may be replaced; a second live session under
        // the same id is refused and the first keeps routing (C_BR_3).
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router);

        var live = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        bridge.AttachPeer(live);

        var duplicate = new FakePeer(new MachineId(0x7u), "X", PeerKind.Legacy);
        Should.Throw<InvalidOperationException>(() => bridge.AttachPeer(duplicate));

        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(live);
        live.Disposed.IsCompleted.ShouldBeFalse();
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
