using System.Collections.Immutable;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service.Tests;

public sealed class HealthSnapshotTests
{
    private static readonly MachineId Self = new(0x00000001u);

    private static readonly AgentProcess Process = new(4242, new DateTimeOffset(2026, 10, 11, 21, 0, 0, TimeSpan.Zero));

    private static PeerHealth Peer(
        string id, string name, PeerState state = PeerState.Connected,
        PeerDirection direction = PeerDirection.Inbound, string? endpoint = null) =>
        new(id, name, PeerKind.Legacy, state, direction, endpoint);

    private static HealthSnapshot SnapshotOf(params PeerHealth[] peers) =>
        new(Self, Self, TimeSpan.FromSeconds(5), peers, [], default, 0, 0, [], Process);

    [Fact]
    public async Task Collect_ReadsPeersMatrixCountersAndOwner()
    {
        using var router = new PacketRouter { SelfId = Self };
        var inbound = new DiagnosticStubPeer(new MachineId(0x0000000Bu), "pc-b")
        {
            Kind = PeerKind.Legacy,
            Direction = PeerDirection.Inbound,
            RemoteEndpoint = "10.0.0.2:51234",
        };
        var outbound = new DiagnosticStubPeer(new MachineId(0x0000000Au), "pc-a")
        {
            Kind = PeerKind.Native,
            State = PeerState.Degraded,
            Direction = PeerDirection.Outbound,
            RemoteEndpoint = "10.0.0.3:15201",
        };
        router.AddPeer(inbound);
        router.AddPeer(outbound);
        await router.DispatchLocalAsync(
            new MouseMoveEvent { Origin = Self, Target = MachineId.None, TimestampUnixNs = 1, DeltaX = 1, DeltaY = 1 },
            CancellationToken.None);
        var slots = ImmutableDictionary.CreateBuilder<(int, int), MachineId>();
        slots[(1, 0)] = inbound.Id;
        slots[(0, 0)] = Self;
        slots[(0, 1)] = outbound.Id;
        var matrix = new MachineMatrix(4, 4, slots.ToImmutable());
        var names = new Dictionary<MachineId, string> { [inbound.Id] = "pc-b" };
        var connectionStatus = new ConnectionStatusRegistry();
        connectionStatus.Register("pc-c", "Legacy").Failed(LinkErrorKind.NameResolution, "No such host is known.");
        connectionStatus.Register("pc-b", "Legacy").Connected();

        var snapshot = HealthSnapshot.Collect(
            router,
            inbound.Id,
            matrix,
            id => names.GetValueOrDefault(id),
            committedSwitches: 3,
            refusedSwitchAttempts: 7,
            uptime: TimeSpan.FromMinutes(2),
            links: connectionStatus.Links,
            process: Process);

        snapshot.Self.ShouldBe(Self);
        snapshot.ActiveMachine.ShouldBe(inbound.Id);
        snapshot.Uptime.ShouldBe(TimeSpan.FromMinutes(2));
        snapshot.CommittedSwitches.ShouldBe(3);
        snapshot.RefusedSwitchAttempts.ShouldBe(7);
        snapshot.Router.RoutedLocal.ShouldBe(1);
        snapshot.Router.RoutedOut.ShouldBe(2);
        snapshot.Peers.Select(p => p.Id).ShouldBe(["0x0000000A", "0x0000000B"]);
        snapshot.Peers[0].ShouldBe(
            new PeerHealth("0x0000000A", "pc-a", PeerKind.Native, PeerState.Degraded, PeerDirection.Outbound, "10.0.0.3:15201"));
        snapshot.Peers[1].Endpoint.ShouldBe("10.0.0.2:51234");
        snapshot.OccupiedSlots.ShouldBe(3);
        snapshot.Matrix.ShouldBe(
        [
            new MatrixSlotHealth(0, 0, "0x00000001", null),
            new MatrixSlotHealth(1, 0, "0x0000000B", "pc-b"),
            new MatrixSlotHealth(0, 1, "0x0000000A", null),
        ]);
        snapshot.Process.ShouldBe(Process);
        snapshot.Links.ShouldBe(
        [
            new LinkHealth("pc-c", "Legacy", LinkPhase.Backoff, LinkErrorKind.NameResolution, connectionStatus.Links[0].Since, 1),
            new LinkHealth("pc-b", "Legacy", LinkPhase.Up, null, connectionStatus.Links[1].Since, 0),
        ]);
        snapshot.LinksDown.ShouldBe(1);
    }

    [Fact]
    public void Collect_OnAnIdleRouter_YieldsAnEmptySnapshot()
    {
        using var router = new PacketRouter { SelfId = Self };

        var snapshot = HealthSnapshot.Collect(
            router, Self, MachineMatrix.Empty(4, 4), _ => null, 0, 0, TimeSpan.Zero, [], Process);

        snapshot.Peers.ShouldBeEmpty();
        snapshot.Links.ShouldBeEmpty();
        snapshot.LinksDown.ShouldBe(0);
        snapshot.Matrix.ShouldBeEmpty();
        snapshot.OccupiedSlots.ShouldBe(0);
        snapshot.Router.ShouldBe(default);
    }

    [Fact]
    public void PeerHealth_TextFormIsCompactAndHasNoEndpoint()
    {
        Peer("0x0000000A", "pc-a", endpoint: "10.0.0.3:15201").ToString()
            .ShouldBe("pc-a[0x0000000A Legacy/Connected/Inbound]");
    }

    [Fact]
    public void Duplicates_TwoLiveSessionsWithTheSameNameAreFlagged()
    {
        var snapshot = SnapshotOf(
            Peer("0x0000000A", "pc-b", direction: PeerDirection.Inbound),
            Peer("0x0000000B", "pc-b", direction: PeerDirection.Outbound),
            Peer("0x0000000C", "pc-c"));

        var group = snapshot.FindDuplicateSessions().ShouldHaveSingleItem();

        group.Name.ShouldBe("pc-b");
        group.Sessions.Select(s => s.Direction).ShouldBe([PeerDirection.Inbound, PeerDirection.Outbound]);
    }

    [Fact]
    public void Duplicates_NamesAreComparedIgnoringCase()
    {
        var snapshot = SnapshotOf(
            Peer("0x0000000A", "PC-B"),
            Peer("0x0000000B", "pc-b"));

        snapshot.FindDuplicateSessions().ShouldHaveSingleItem().Sessions.Count.ShouldBe(2);
    }

    [Fact]
    public void Duplicates_ALostSessionDoesNotCount()
    {
        var snapshot = SnapshotOf(
            Peer("0x0000000A", "pc-b", PeerState.Lost),
            Peer("0x0000000B", "pc-b"));

        snapshot.FindDuplicateSessions().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(PeerState.Connected)]
    [InlineData(PeerState.Degraded)]
    [InlineData(PeerState.Handshaking)]
    [InlineData(PeerState.Discovered)]
    public void Duplicates_EveryNonLostStateCounts(PeerState state)
    {
        var snapshot = SnapshotOf(
            Peer("0x0000000A", "pc-b", state),
            Peer("0x0000000B", "pc-b"));

        snapshot.FindDuplicateSessions().ShouldHaveSingleItem();
    }

    [Fact]
    public void Duplicates_BlankNamesAreNeverGrouped()
    {
        var snapshot = SnapshotOf(
            Peer("0x0000000A", ""),
            Peer("0x0000000B", "  "),
            Peer("0x0000000C", ""));

        snapshot.FindDuplicateSessions().ShouldBeEmpty();
    }

    [Fact]
    public void Duplicates_EachNameYieldsItsOwnGroup()
    {
        var snapshot = SnapshotOf(
            Peer("0x0000000A", "pc-b"),
            Peer("0x0000000B", "pc-b"),
            Peer("0x0000000C", "pc-c"),
            Peer("0x0000000D", "pc-c"),
            Peer("0x0000000E", "pc-c"));

        snapshot.FindDuplicateSessions().Select(g => (g.Name, g.Sessions.Count))
            .ShouldBe([("pc-b", 2), ("pc-c", 3)], ignoreOrder: true);
    }

    [Fact]
    public void Duplicates_DistinctNamesAreFine()
    {
        SnapshotOf(Peer("0x0000000A", "pc-a"), Peer("0x0000000B", "pc-b"))
            .FindDuplicateSessions().ShouldBeEmpty();
    }
}
