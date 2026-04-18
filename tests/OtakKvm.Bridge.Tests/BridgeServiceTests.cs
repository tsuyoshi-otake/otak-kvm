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

        public void PushIncoming(InputEvent evt) => _incoming.Writer.TryWrite(evt);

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
            return ValueTask.CompletedTask;
        }
    }
}
