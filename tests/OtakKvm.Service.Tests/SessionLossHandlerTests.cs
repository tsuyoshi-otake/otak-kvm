using System.Collections.Immutable;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Input.State;
using OtakKvm.Input.Switching;
using OtakKvm.Service;

namespace OtakKvm.Service.Tests;

/// <summary>
/// A session that dies must not keep owning input (observed: unplugging the
/// controlled peer left every keystroke going to a dead session until the
/// service was restarted), and a late notice for a replaced session must not
/// pull control away from its healthy successor (TLA+ finding F3).
/// </summary>
public sealed class SessionLossHandlerTests
{
    private static readonly MachineId Self = new(0x11111111u);
    private static readonly MachineId PeerA = new(0x22222222u);
    private static readonly MachineId PeerB = new(0x33333333u);

    [Fact]
    public void OwnerDropping_ReturnsControlToThisMachine()
    {
        var (ownership, switcher, live) = SwitcherOwnedBy(PeerA, out var peer);

        // Router removal happens before PeerDetached is raised.
        live.Remove(peer);
        Handler(switcher, live, _ => { }).OnPeerDetached(peer);

        ownership.ActiveMachine.ShouldBe(Self);
        ownership.IsLocal.ShouldBeTrue();
    }

    [Fact]
    public void LateDetachOfReplacedSession_KeepsHealthyOwner()
    {
        // The old session's pump completed after a reconnect registered a new
        // session under the same id, and the user is working on it.
        var (ownership, switcher, live) = SwitcherOwnedBy(PeerA, out var old);
        live.Remove(old);
        live.Add(new StubPeer(PeerA, "laptop"));

        Handler(switcher, live, _ => { }).OnPeerDetached(old);

        ownership.ActiveMachine.ShouldBe(PeerA);
    }

    [Fact]
    public void NonOwnerDropping_LeavesOwnershipAlone()
    {
        var (ownership, switcher, live) = SwitcherOwnedBy(PeerA, out _);
        var other = new StubPeer(PeerB, "desktop");

        Handler(switcher, live, _ => { }).OnPeerDetached(other);

        ownership.ActiveMachine.ShouldBe(PeerA);
    }

    [Fact]
    public void LiveSessionWithSameName_IsRePlaced()
    {
        // MWB reconnected under a new id before the old session was reaped.
        var placed = new List<MachineId>();
        var successor = new StubPeer(PeerB, "LAPTOP");
        var handler = new SessionLossHandler(_ => false, () => [successor], p => placed.Add(p.Id));

        handler.OnPeerDetached(new StubPeer(PeerA, "laptop"));

        placed.ShouldBe([PeerB]);
    }

    [Fact]
    public void LostOrDifferentlyNamedSessions_AreNotRePlaced()
    {
        var placed = new List<MachineId>();
        var lost = new StubPeer(PeerB, "laptop", PeerState.Lost);
        var other = new StubPeer(new MachineId(0x44444444u), "desktop");
        var dropped = new StubPeer(PeerA, "laptop");
        var handler = new SessionLossHandler(
            _ => false, () => [lost, other, dropped], p => placed.Add(p.Id));

        handler.OnPeerDetached(dropped);

        placed.ShouldBeEmpty();
    }

    [Fact]
    public void DetachedPeerId_IsWhatTheReturnChecks()
    {
        var asked = new List<MachineId>();
        var handler = new SessionLossHandler(id => { asked.Add(id); return false; }, () => [], _ => { });

        handler.OnPeerDetached(new StubPeer(PeerA, "laptop"));

        asked.ShouldBe([PeerA]);
    }

    [Fact]
    public void SessionLossReturn_IsLoggedOnlyWhenControlCameBack()
    {
        // 3020 is what tools/Analyze-KvmDiag.ps1 reads as "control returned"
        // (OwnerDroppedWithoutReturn); a 3020 without a return would hide a
        // stuck cursor, a missing one would raise a false flag.
        var log = new DiagnosticLogCapture<SessionLossHandler>();
        var outcomes = new Queue<bool>([true, false]);
        var handler = new SessionLossHandler(_ => outcomes.Dequeue(), () => [], _ => { }, log);

        handler.OnPeerDetached(new StubPeer(PeerA, "laptop"));
        handler.OnPeerDetached(new StubPeer(PeerB, "desktop"));

        var entry = log.WithId(3020).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<MachineId>("PeerId").ShouldBe(PeerA);
        entry.Prop<string>("Name").ShouldBe("laptop");
    }

    [Fact]
    public void OverlappingReconnect_WithTheRealStore_LeavesOneSlot()
    {
        // #11 end to end: the new session is placed while the old one still
        // holds the name's slot, then the old one detaches (router removal
        // first) and the handler places the new one again.
        var root = Path.Combine(Path.GetTempPath(), "otak-kvm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new MatrixStore(Path.Combine(root, "matrix.json"));
            var old = new StubPeer(PeerA, "laptop");
            var successor = new StubPeer(PeerB, "laptop");
            var live = new List<IPeer> { old };
            void Place(IPeer p) => store.EnsurePeer(Self, p.Id, p.DisplayName, id => live.Exists(l => l.Id == id));
            Place(old);
            live.Add(successor);
            Place(successor);
            store.Current.Slots.Count.ShouldBe(3);

            live.Remove(old);
            new SessionLossHandler(_ => false, () => live, Place).OnPeerDetached(old);

            store.Current.Slots.Count.ShouldBe(2);
            store.Current.At(1, 0).ShouldBe(PeerB);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Matrix Self(0,0) | owner(1,0); the owner's session is live and owns input.
    private static (CursorOwnership Ownership, MachineSwitcher Switcher, List<IPeer> Live) SwitcherOwnedBy(
        MachineId owner, out IPeer session)
    {
        var ownership = new CursorOwnership(Self);
        var live = new List<IPeer>();
        var matrix = new MachineMatrix(4, 4, ImmutableDictionary<(int, int), MachineId>.Empty
            .Add((0, 0), Self).Add((1, 0), owner));
        var switcher = new MachineSwitcher(
            ownership, () => matrix, _ => { }, _ => { },
            isReachable: id => live.Exists(p => p.Id == id),
            screenProvider: () => new ScreenConfiguration(0, 0, 1920, 1080));
        session = new StubPeer(owner, "laptop");
        live.Add(session);
        switcher.SwitchToIndex(1).ShouldBeTrue();
        ownership.ActiveMachine.ShouldBe(owner);
        return (ownership, switcher, live);
    }

    private static SessionLossHandler Handler(MachineSwitcher switcher, List<IPeer> live, Action<IPeer> place) =>
        new(id => switcher.ReturnLocalIfUnreachable(id), () => live, place);

    private sealed class StubPeer(MachineId id, string name, PeerState state = PeerState.Connected) : IPeer
    {
        public MachineId Id { get; } = id;
        public string DisplayName { get; } = name;
        public PeerKind Kind => PeerKind.Legacy;
        public PeerState State { get; } = state;
        public ChannelReader<InputEvent> Incoming { get; } = Channel.CreateUnbounded<InputEvent>().Reader;

        public event Action<IPeer, PeerState>? StateChanged { add { } remove { } }

        public ValueTask SendAsync(InputEvent evt, CancellationToken ct) => ValueTask.CompletedTask;
        public Task ReconnectAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
