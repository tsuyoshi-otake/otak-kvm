using System.Threading.Channels;
using OtakKvm.Core;

namespace OtakKvm.Core.Tests;

public class PacketRouterTests
{
    [Fact]
    public async Task DispatchLocal_BroadcastsToAllPeers()
    {
        using var router = new PacketRouter();
        router.SelfId = new MachineId(1);
        var a = new FakePeer(new MachineId(2));
        var b = new FakePeer(new MachineId(3));
        router.AddPeer(a);
        router.AddPeer(b);

        await router.DispatchLocalAsync(MakeMove(router.SelfId, MachineId.None, 1), CancellationToken.None);

        a.Sent.Count.ShouldBe(1);
        b.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task DispatchLocal_TargetedGoesToSinglePeer()
    {
        using var router = new PacketRouter();
        router.SelfId = new MachineId(1);
        var a = new FakePeer(new MachineId(2));
        var b = new FakePeer(new MachineId(3));
        router.AddPeer(a);
        router.AddPeer(b);

        await router.DispatchLocalAsync(MakeMove(router.SelfId, a.Id, 10), CancellationToken.None);

        a.Sent.Count.ShouldBe(1);
        b.Sent.Count.ShouldBe(0);
    }

    [Fact]
    public async Task DispatchRemote_DoesNotEchoBack()
    {
        using var router = new PacketRouter();
        router.SelfId = new MachineId(1);
        var a = new FakePeer(new MachineId(2));
        var b = new FakePeer(new MachineId(3));
        router.AddPeer(a);
        router.AddPeer(b);

        var evt = MakeMove(a.Id, MachineId.None, 42);
        await router.DispatchRemoteAsync(a, evt, CancellationToken.None);

        a.Sent.Count.ShouldBe(0);
        b.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task DispatchRemote_DropsDuplicateOriginTimestamp()
    {
        using var router = new PacketRouter();
        router.SelfId = new MachineId(1);
        var a = new FakePeer(new MachineId(2));
        var b = new FakePeer(new MachineId(3));
        router.AddPeer(a);
        router.AddPeer(b);

        var evt = MakeMove(a.Id, MachineId.None, 99);
        await router.DispatchRemoteAsync(a, evt, CancellationToken.None);
        await router.DispatchRemoteAsync(a, evt, CancellationToken.None); // duplicate

        b.Sent.Count.ShouldBe(1);
    }

    private static MouseMoveEvent MakeMove(MachineId origin, MachineId target, long ts) => new()
    {
        Origin = origin,
        Target = target,
        TimestampUnixNs = ts,
        DeltaX = 1,
        DeltaY = 2,
    };

    private sealed class FakePeer : IPeer
    {
        private readonly Channel<InputEvent> _in = Channel.CreateUnbounded<InputEvent>();

        public FakePeer(MachineId id)
        {
            Id = id;
        }

        public MachineId Id { get; }

        public string DisplayName => Id.ToString();

        public PeerKind Kind => PeerKind.Native;

        public PeerState State => PeerState.Connected;

        public event Action<IPeer, PeerState>? StateChanged;

        public ChannelReader<InputEvent> Incoming => _in.Reader;

        public List<InputEvent> Sent { get; } = [];

        public ValueTask SendAsync(InputEvent evt, CancellationToken ct)
        {
            Sent.Add(evt);
            return ValueTask.CompletedTask;
        }

        public Task ReconnectAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            _ = StateChanged;
            return ValueTask.CompletedTask;
        }
    }
}
