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

    [Fact]
    public async Task DispatchRemote_SameOriginAndMillisecond_DifferentSequence_AreBothRouted()
    {
        using var router = new PacketRouter();
        router.SelfId = new MachineId(1);
        var a = new FakePeer(new MachineId(2));
        var b = new FakePeer(new MachineId(3));
        router.AddPeer(a);
        router.AddPeer(b);
        var delivered = 0;
        router.DeliverLocal = (_, _) => delivered++;

        // A key press and its release inside one millisecond.
        await router.DispatchRemoteAsync(a, MakeKey(a.Id, 5_000_000, KeyState.Down, sequence: 1), CancellationToken.None);
        await router.DispatchRemoteAsync(a, MakeKey(a.Id, 5_000_000, KeyState.Up, sequence: 2), CancellationToken.None);

        delivered.ShouldBe(2);
        b.Sent.Count.ShouldBe(2);
        router.GetCounters().EchoDropped.ShouldBe(0);
    }

    [Fact]
    public async Task DispatchRemote_OwnEventComingBack_IsDroppedByOrigin()
    {
        using var router = new PacketRouter();
        router.SelfId = new MachineId(1);
        var a = new FakePeer(new MachineId(2));
        var b = new FakePeer(new MachineId(3));
        router.AddPeer(a);
        router.AddPeer(b);
        var delivered = 0;
        router.DeliverLocal = (_, _) => delivered++;

        // A bridge on the far side relayed our broadcast back to us; MWB
        // renumbers it, so only the origin identifies it.
        var echo = MakeKey(router.SelfId, 6_000_000, KeyState.Down, sequence: 900);
        await router.DispatchRemoteAsync(a, echo, CancellationToken.None);

        delivered.ShouldBe(0);
        b.Sent.ShouldBeEmpty();
        router.GetCounters().EchoDropped.ShouldBe(1);
    }

    [Fact]
    public async Task DispatchLocal_IsNeverDroppedAsEcho_AndIsNumbered()
    {
        using var router = new PacketRouter();
        router.SelfId = new MachineId(1);
        var a = new FakePeer(new MachineId(2));
        router.AddPeer(a);

        // The hook stamps milliseconds, so two local events can be equal.
        var down = MakeKey(router.SelfId, 7_000_000, KeyState.Down, sequence: 0);
        var up = MakeKey(router.SelfId, 7_000_000, KeyState.Up, sequence: 0);
        await router.DispatchLocalAsync(down, CancellationToken.None);
        await router.DispatchLocalAsync(up, CancellationToken.None);
        await router.DispatchLocalAsync(down, CancellationToken.None);

        a.Sent.Count.ShouldBe(3);
        a.Sent.Select(e => e.Sequence).ShouldBeUnique();
        a.Sent.ShouldAllBe(e => e.Sequence > 0);
        router.GetCounters().EchoDropped.ShouldBe(0);
    }

    [Fact]
    public async Task DispatchLocal_KeepsASequenceTheCallerAlreadySet()
    {
        using var router = new PacketRouter();
        router.SelfId = new MachineId(1);
        var a = new FakePeer(new MachineId(2));
        router.AddPeer(a);

        await router.DispatchLocalAsync(MakeKey(router.SelfId, 1, KeyState.Down, sequence: 77), CancellationToken.None);

        a.Sent.ShouldHaveSingleItem().Sequence.ShouldBe(77);
    }

    private static KeyEvent MakeKey(MachineId origin, long ts, KeyState state, long sequence) => new()
    {
        Origin = origin,
        Target = MachineId.None,
        TimestampUnixNs = ts,
        Sequence = sequence,
        VirtualKey = 0x41,
        ScanCode = 0x1E,
        State = state,
    };

    private static MouseMoveEvent MakeMove(MachineId origin, MachineId target, long ts) => new()
    {
        Origin = origin,
        Target = target,
        TimestampUnixNs = ts,
        DeltaX = 1,
        DeltaY = 2,
    };

    [Fact]
    public void RemovePeer_ByInstance_DoesNotEvictNewerPeerWithSameId()
    {
        using var router = new PacketRouter();
        var old = new FakePeer(new MachineId(0x10u));
        var fresh = new FakePeer(new MachineId(0x10u));
        router.AddPeer(old);
        router.RemovePeer(old).ShouldBeTrue();
        router.AddPeer(fresh);

        router.RemovePeer(old).ShouldBeFalse();
        router.HasPeer(fresh.Id).ShouldBeTrue();
        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(fresh);
    }

    [Fact]
    public void HasPeers_FollowsTheRegisteredPeers()
    {
        using var router = new PacketRouter();
        router.HasPeers.ShouldBeFalse();
        var peer = new FakePeer(new MachineId(0x10u));

        router.AddPeer(peer);
        router.HasPeers.ShouldBeTrue();

        router.RemovePeer(peer);
        router.HasPeers.ShouldBeFalse();
    }

    [Fact]
    public void ReplacePeer_SwapsTheInstance_WithoutTheIdEverBeingUnregistered()
    {
        using var router = new PacketRouter();
        var old = new FakePeer(new MachineId(0x10u));
        var standby = new FakePeer(new MachineId(0x10u));
        router.AddPeer(old);

        router.ReplacePeer(old, standby).ShouldBeTrue();

        router.HasPeer(old.Id).ShouldBeTrue();
        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(standby);
        router.RemovePeer(old).ShouldBeFalse();
    }

    [Fact]
    public void ReplacePeer_LeavesAnotherInstance_InPlace()
    {
        using var router = new PacketRouter();
        var registered = new FakePeer(new MachineId(0x10u));
        var stale = new FakePeer(new MachineId(0x10u));
        router.AddPeer(registered);

        router.ReplacePeer(stale, new FakePeer(new MachineId(0x10u))).ShouldBeFalse();

        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(registered);
    }

    [Fact]
    public void ReplacePeer_RefusesADifferentId()
    {
        using var router = new PacketRouter();
        var old = new FakePeer(new MachineId(0x10u));
        router.AddPeer(old);

        Should.Throw<ArgumentException>(() => router.ReplacePeer(old, new FakePeer(new MachineId(0x11u))));

        router.Peers.ShouldHaveSingleItem().ShouldBeSameAs(old);
    }

    [Fact]
    public async Task DispatchRemote_AddressedToSelf_IsDeliveredLocallyAndNotForwarded()
    {
        using var router = new PacketRouter();
        router.SelfId = new MachineId(1);
        var a = new FakePeer(new MachineId(2));
        var b = new FakePeer(new MachineId(3));
        router.AddPeer(a);
        router.AddPeer(b);
        var delivered = new List<(IPeer Source, InputEvent Evt)>();
        router.DeliverLocal = (source, evt) => delivered.Add((source, evt));

        var evt = MakeMove(a.Id, router.SelfId, 7);
        await router.DispatchRemoteAsync(a, evt, CancellationToken.None);

        delivered.ShouldHaveSingleItem().ShouldBe((a, (InputEvent)evt));
        b.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task DispatchRemote_Broadcast_IsDeliveredLocallyAndForwarded()
    {
        using var router = new PacketRouter();
        router.SelfId = new MachineId(1);
        var a = new FakePeer(new MachineId(2));
        var b = new FakePeer(new MachineId(3));
        router.AddPeer(a);
        router.AddPeer(b);
        var delivered = 0;
        router.DeliverLocal = (_, _) => delivered++;

        await router.DispatchRemoteAsync(a, MakeMove(a.Id, MachineId.None, 8), CancellationToken.None);

        delivered.ShouldBe(1);
        b.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task DispatchLocal_TargetedKey_WithThreePeers_ReachesOnlyTheOwner()
    {
        // #25: input for one PC must not be seen by the others.
        using var router = new PacketRouter();
        router.SelfId = new MachineId(1);
        var a = new FakePeer(new MachineId(2));
        var b = new FakePeer(new MachineId(3));
        var c = new FakePeer(new MachineId(4));
        router.AddPeer(a);
        router.AddPeer(b);
        router.AddPeer(c);

        await router.DispatchLocalAsync(
            MakeKey(router.SelfId, 10, KeyState.Down, sequence: 0) with { Target = b.Id },
            CancellationToken.None);

        a.Sent.ShouldBeEmpty();
        b.Sent.ShouldHaveSingleItem().Target.ShouldBe(b.Id);
        c.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task DispatchRemote_ForAnotherPeer_IsNotDeliveredLocally()
    {
        using var router = new PacketRouter();
        router.SelfId = new MachineId(1);
        var a = new FakePeer(new MachineId(2));
        var b = new FakePeer(new MachineId(3));
        router.AddPeer(a);
        router.AddPeer(b);
        var delivered = 0;
        router.DeliverLocal = (_, _) => delivered++;

        await router.DispatchRemoteAsync(a, MakeMove(a.Id, b.Id, 9), CancellationToken.None);

        delivered.ShouldBe(0);
        b.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task DispatchRemote_ThrowingLocalSink_StillForwardsAndDoesNotThrow()
    {
        using var router = new PacketRouter();
        router.SelfId = new MachineId(1);
        var a = new FakePeer(new MachineId(2));
        var b = new FakePeer(new MachineId(3));
        router.AddPeer(a);
        router.AddPeer(b);
        router.DeliverLocal = (_, _) => throw new InvalidOperationException("injector down");

        await Should.NotThrowAsync(async () =>
            await router.DispatchRemoteAsync(a, MakeMove(a.Id, MachineId.None, 10), CancellationToken.None));
        b.Sent.Count.ShouldBe(1);
    }

    private static ClipboardTextEvent Copied(MachineId origin, string text) => new()
    {
        Origin = origin,
        Target = MachineId.None,
        TimestampUnixNs = 7,
        Text = text,
    };

    // The user copied it on this machine, then copied the same thing again on
    // the only other one: nothing can have gone around.
    [Fact]
    public async Task CopiedTextComingBack_IsDelivered_WhileOnlyOnePeerIsConnected()
    {
        var delivered = new List<InputEvent>();
        using var router = new PacketRouter { SelfId = new MachineId(1), DeliverLocal = (_, evt) => delivered.Add(evt) };
        var a = new FakePeer(new MachineId(2));
        router.AddPeer(a);
        await router.DispatchLocalAsync(Copied(router.SelfId, "same"), CancellationToken.None);

        await router.DispatchRemoteAsync(a, Copied(a.Id, "same"), CancellationToken.None);

        delivered.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CopiedTextThatWentAround_IsNeitherDeliveredNorForwarded()
    {
        var delivered = new List<InputEvent>();
        using var router = new PacketRouter { SelfId = new MachineId(1), DeliverLocal = (_, evt) => delivered.Add(evt) };
        var a = new FakePeer(new MachineId(2));
        var b = new FakePeer(new MachineId(3));
        router.AddPeer(a);
        router.AddPeer(b);
        await router.DispatchRemoteAsync(a, Copied(a.Id, "same"), CancellationToken.None);

        await router.DispatchRemoteAsync(b, Copied(b.Id, "same"), CancellationToken.None);
        await router.DispatchLocalAsync(Copied(router.SelfId, "mine"), CancellationToken.None);
        await router.DispatchRemoteAsync(b, Copied(b.Id, "mine"), CancellationToken.None);

        delivered.Count.ShouldBe(1);
        a.Sent.Count.ShouldBe(1);
        b.Sent.Count.ShouldBe(2);
        router.GetCounters().EchoDropped.ShouldBe(2);
    }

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
