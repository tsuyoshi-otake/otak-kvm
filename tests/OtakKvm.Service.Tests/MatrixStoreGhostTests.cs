using System.Text.Json;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Ipc;
using OtakKvm.Service;

namespace OtakKvm.Service.Tests;

/// <summary>
/// Slots that stop leading anywhere (#11). MWB presents a new MachineId on
/// every handshake; a reconnect that overlaps the old session must not leave
/// a second slot behind, a live session's slot is never taken, and nameless
/// machines that stay away for <see cref="MatrixStore.GhostRetention"/> are
/// taken out of the matrix.
/// </summary>
public sealed class MatrixStoreGhostTests : IDisposable
{
    private static readonly MachineId Self = new(0xA0000001u);
    private readonly string _root;
    private readonly string _path;
    private readonly ManualTimerClock _clock = new();
    private readonly DiagnosticLogCapture<MatrixStore> _log = new();

    public MatrixStoreGhostTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "otak-kvm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _path = Path.Combine(_root, "matrix.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private DateTimeOffset Now => _clock.GetUtcNow();

    private MatrixStore NewStore() => new(_path, _log, _clock, null);

    private static bool NoneConnected(MachineId _) => false;

    private void WriteFile(params object[] slots) =>
        File.WriteAllText(_path, JsonSerializer.Serialize(new { Width = 4, Height = 4, Slots = slots }));

    private static object Slot(int x, int y, MachineId id, string? name = null, DateTimeOffset? lastSeen = null) =>
        new { X = x, Y = y, MachineId = id.Value, Name = name, LastSeen = lastSeen };

    private DateTimeOffset? LastSeenInFile(MachineId id)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(_path));
        var slot = doc.RootElement.GetProperty("Slots").EnumerateArray()
            .Single(s => s.GetProperty("MachineId").GetUInt32() == id.Value);
        return slot.TryGetProperty("LastSeen", out var seen) && seen.ValueKind != JsonValueKind.Null
            ? seen.GetDateTimeOffset()
            : null;
    }

    private IReadOnlyList<CapturedLogEntry> GhostLines => _log.WithId(KvmLogEvents.MatrixGhostsRemoved.Id);

    [Fact]
    public void TenReconnectsUnderNewIds_LeaveOneSlot()
    {
        var store = NewStore();

        for (var i = 1u; i <= 10; i++)
        {
            var placement = store.EnsurePeer(Self, new MachineId(i), "pc-b", NoneConnected);
            (placement.X, placement.Y).ShouldBe((1, 0));
        }

        store.Current.Slots.Count.ShouldBe(2);
        store.Current.At(1, 0).ShouldBe(new MachineId(10u));
        store.NameOf(new MachineId(9u)).ShouldBeNull();
    }

    [Fact]
    public void TenOverlappingReconnects_LeaveOneSlot()
    {
        // MWB reconnects under a new id while the old session is still being
        // reaped; SessionLossHandler places the new one again once the old
        // one is gone (router removal comes first).
        var store = NewStore();
        var live = new HashSet<MachineId> { new(1u) };
        store.EnsurePeer(Self, new MachineId(1u), "pc-b", live.Contains);

        for (var i = 2u; i <= 11; i++)
        {
            var old = new MachineId(i - 1);
            var next = new MachineId(i);
            live.Add(next);

            var interim = store.EnsurePeer(Self, next, "pc-b", live.Contains);
            interim.Kind.ShouldBe(PeerPlacementKind.PlacedEmpty);
            (interim.X, interim.Y).ShouldBe((2, 0));
            store.Current.At(1, 0).ShouldBe(old);

            live.Remove(old);
            var moved = store.EnsurePeer(Self, next, "pc-b", live.Contains);

            moved.Kind.ShouldBe(PeerPlacementKind.MovedToSameName);
            (moved.X, moved.Y).ShouldBe((1, 0));
            moved.Replaced.ShouldBe(old);
            store.Current.Slots.Count.ShouldBe(2);
            store.Current.At(1, 0).ShouldBe(next);
            store.NameOf(old).ShouldBeNull();
        }

        new MatrixStore(_path).Current.Slots.Count.ShouldBe(2);
    }

    [Fact]
    public void WaitingPeer_MovesOnlyOnce()
    {
        var store = NewStore();
        var live = new HashSet<MachineId> { new(1u), new(2u) };
        store.EnsurePeer(Self, new MachineId(1u), "pc-b", live.Contains);
        store.EnsurePeer(Self, new MachineId(2u), "pc-b", live.Contains);
        live.Remove(new MachineId(1u));
        store.EnsurePeer(Self, new MachineId(2u), "pc-b", live.Contains).Kind.ShouldBe(PeerPlacementKind.MovedToSameName);

        // Another session of the name comes and goes; the one that already
        // moved stays where it is when it is placed again.
        live.Add(new MachineId(3u));
        store.EnsurePeer(Self, new MachineId(3u), "pc-b", live.Contains);
        live.Remove(new MachineId(3u));

        store.EnsurePeer(Self, new MachineId(2u), "pc-b", live.Contains).Kind.ShouldBe(PeerPlacementKind.AlreadyPresent);
        store.Current.At(1, 0).ShouldBe(new MachineId(2u));
    }

    [Fact]
    public void LiveSessionsSlot_IsNeverTakenBySameName()
    {
        // Two PCs that share a display name, both connected: the second one
        // gets its own slot instead of pushing the first out.
        var store = NewStore();
        var live = new HashSet<MachineId> { new(1u), new(2u) };
        store.EnsurePeer(Self, new MachineId(1u), "pc-b", live.Contains);

        var placement = store.EnsurePeer(Self, new MachineId(2u), "PC-B", live.Contains);

        placement.Kind.ShouldBe(PeerPlacementKind.PlacedEmpty);
        store.Current.At(1, 0).ShouldBe(new MachineId(1u));
        store.Current.At(2, 0).ShouldBe(new MachineId(2u));

        // Still both live: re-placing either changes nothing.
        store.EnsurePeer(Self, new MachineId(2u), "PC-B", live.Contains).Kind.ShouldBe(PeerPlacementKind.AlreadyPresent);
        store.EnsurePeer(Self, new MachineId(1u), "pc-b", live.Contains).Kind.ShouldBe(PeerPlacementKind.AlreadyPresent);
        store.Current.Slots.Count.ShouldBe(3);
    }

    [Fact]
    public void SameName_TakesTheFirstDisconnectedSlotInReadingOrder()
    {
        WriteFile(
            Slot(0, 0, Self),
            Slot(1, 0, new MachineId(0x12u), "pc-b"),
            Slot(3, 1, new MachineId(0x10u), "pc-b"),
            Slot(2, 0, new MachineId(0x11u), "pc-b"),
            Slot(0, 2, new MachineId(0x13u), "pc-b"));
        var store = NewStore();

        var placement = store.EnsurePeer(Self, new MachineId(0x20u), "pc-b", id => id == new MachineId(0x12u));

        placement.Kind.ShouldBe(PeerPlacementKind.ReplacedSameName);
        (placement.X, placement.Y).ShouldBe((2, 0));
        placement.Replaced.ShouldBe(new MachineId(0x11u));
        store.Current.At(1, 0).ShouldBe(new MachineId(0x12u));
        store.Current.At(3, 1).ShouldBe(new MachineId(0x10u));
    }

    [Fact]
    public void NamelessMachinesAwayForTheRetention_AreRemoved_OthersStay()
    {
        var retention = MatrixStore.GhostRetention;
        WriteFile(
            Slot(0, 0, Self),
            Slot(1, 0, new MachineId(111u), lastSeen: Now - TimeSpan.FromDays(8)),
            Slot(2, 0, new MachineId(222u), lastSeen: Now - TimeSpan.FromDays(6)),
            Slot(3, 0, new MachineId(333u), lastSeen: Now - retention),
            Slot(0, 1, new MachineId(444u), lastSeen: Now - retention + TimeSpan.FromSeconds(1)));
        var store = NewStore();

        var placement = store.EnsurePeer(Self, new MachineId(0x9u), "pc-b", NoneConnected);

        // (1,0) is empty once 111 is gone, so this is a plain placement.
        placement.Kind.ShouldBe(PeerPlacementKind.PlacedEmpty);
        (placement.X, placement.Y).ShouldBe((1, 0));
        store.Current.At(2, 0).ShouldBe(new MachineId(222u));
        store.Current.At(3, 0).ShouldBe(MachineId.None);
        store.Current.At(0, 1).ShouldBe(new MachineId(444u));
        store.Current.Slots.Count.ShouldBe(4);

        var line = GhostLines.ShouldHaveSingleItem();
        line.Level.ShouldBe(Microsoft.Extensions.Logging.LogLevel.Information);
        line.Prop<int>("Count").ShouldBe(2);
        line.Prop<int>("RetentionDays").ShouldBe(7);
        line.Prop<string>("Ids").ShouldBe("0x0000006F, 0x0000014D");

        new MatrixStore(_path).Current.At(3, 0).ShouldBe(MachineId.None);
    }

    [Fact]
    public void NamedConnectedAndSelfSlots_StayHoweverOld()
    {
        var old = Now - TimeSpan.FromDays(30);
        WriteFile(
            Slot(0, 0, Self, lastSeen: old),
            Slot(1, 0, new MachineId(0x20u), "pc-x", old),
            Slot(2, 0, new MachineId(0x21u), lastSeen: old));
        var store = NewStore();

        var placement = store.EnsurePeer(Self, new MachineId(0x30u), "pc-c", id => id == new MachineId(0x21u));

        placement.Kind.ShouldBe(PeerPlacementKind.PlacedEmpty);
        (placement.X, placement.Y).ShouldBe((3, 0));
        store.Current.At(0, 0).ShouldBe(Self);
        store.Current.At(1, 0).ShouldBe(new MachineId(0x20u));
        store.Current.At(2, 0).ShouldBe(new MachineId(0x21u));
        GhostLines.ShouldBeEmpty();
    }

    [Fact]
    public void ConnectedNamelessMachine_IsSeenWhenAnotherPeerConnects()
    {
        // At (3,0), past the empty slots, so placement never reuses it.
        WriteFile(
            Slot(0, 0, Self),
            Slot(3, 0, new MachineId(0x21u), lastSeen: Now - TimeSpan.FromDays(30)));
        var store = NewStore();
        store.EnsurePeer(Self, new MachineId(0x30u), "pc-c", id => id == new MachineId(0x21u));
        LastSeenInFile(new MachineId(0x21u)).ShouldBe(Now);

        _clock.Advance(TimeSpan.FromDays(6));
        store.EnsurePeer(Self, new MachineId(0x31u), "pc-d", NoneConnected).X.ShouldBe(2);

        store.Current.At(3, 0).ShouldBe(new MachineId(0x21u));
        GhostLines.ShouldBeEmpty();
    }

    [Fact]
    public void FileWithoutLastSeen_CountsFromLoad()
    {
        WriteFile(Slot(0, 0, Self), Slot(1, 0, new MachineId(111u)), Slot(2, 0, new MachineId(222u)));
        var store = NewStore();

        _clock.Advance(MatrixStore.GhostRetention - TimeSpan.FromSeconds(1));
        store.EnsurePeer(Self, new MachineId(0x9u), "pc-b", NoneConnected).Kind.ShouldBe(PeerPlacementKind.ReplacedStale);
        GhostLines.ShouldBeEmpty();

        _clock.Advance(TimeSpan.FromSeconds(1));
        store.EnsurePeer(Self, new MachineId(0xAu), "pc-c", NoneConnected).Kind.ShouldBe(PeerPlacementKind.PlacedEmpty);

        GhostLines.ShouldHaveSingleItem().Prop<string>("Ids").ShouldBe("0x000000DE");
    }

    [Fact]
    public void LastSeen_SurvivesARestart()
    {
        // The age of a ghost must not start over each time the service
        // restarts, or a machine that restarts daily never loses its ghosts.
        // The file predates LastSeen, and the connect changes no slot.
        WriteFile(Slot(0, 0, Self), Slot(1, 0, new MachineId(0x30u), "pc-c"), Slot(2, 0, new MachineId(222u)));
        NewStore().EnsurePeer(Self, new MachineId(0x30u), "pc-c", NoneConnected).Kind
            .ShouldBe(PeerPlacementKind.AlreadyPresent);
        var seenAt = LastSeenInFile(new MachineId(222u)).ShouldNotBeNull();

        _clock.Advance(MatrixStore.GhostRetention);
        NewStore().EnsurePeer(Self, new MachineId(0x30u), "pc-c", NoneConnected);

        seenAt.ShouldBe(Now - MatrixStore.GhostRetention);
        GhostLines.ShouldHaveSingleItem().Prop<string>("Ids").ShouldBe("0x000000DE");
    }

    [Fact]
    public void LastSeen_IsWrittenAtMostOncePerResolution()
    {
        var store = NewStore();
        var peer = new MachineId(0x1u);
        store.EnsurePeer(Self, peer, "pc-b", NoneConnected);
        var start = Now;
        var revision = store.Snapshot().Revision;
        var bytes = File.ReadAllBytes(_path);

        _clock.Advance(MatrixStore.SeenResolution - TimeSpan.FromSeconds(1));
        store.EnsurePeer(Self, peer, "pc-b", NoneConnected).Kind.ShouldBe(PeerPlacementKind.AlreadyPresent);

        File.ReadAllBytes(_path).ShouldBe(bytes);
        store.Snapshot().Revision.ShouldBe(revision);
        LastSeenInFile(peer).ShouldBe(start);

        _clock.Advance(TimeSpan.FromSeconds(1));
        store.EnsurePeer(Self, peer, "pc-b", NoneConnected);

        LastSeenInFile(peer).ShouldBe(Now);
    }

    [Fact]
    public void NoRoom_DoesNotRewriteTheFile()
    {
        // Every slot holds self or a named machine; a peer that cannot be
        // placed must not touch the file each time it connects.
        var slots = new List<object> { Slot(0, 0, Self) };
        for (var i = 1; i < 4; i++)
        {
            slots.Add(Slot(i, 0, new MachineId((uint)i), "pc-" + i));
        }

        File.WriteAllText(_path, JsonSerializer.Serialize(new { Width = 4, Height = 1, Slots = slots }));
        var store = NewStore();
        var revision = store.Snapshot().Revision;

        store.EnsurePeer(Self, new MachineId(0x99u), "pc-z", NoneConnected).Kind.ShouldBe(PeerPlacementKind.NoRoom);

        store.Snapshot().Revision.ShouldBe(revision);
    }

    [Fact]
    public void NoRoom_StillRecordsWhoIsConnected()
    {
        // A connected nameless machine holds the last slot. The peer that
        // finds no room must not cost it its last-seen time, or it counts
        // as a ghost too early.
        File.WriteAllText(_path, JsonSerializer.Serialize(new
        {
            Width = 2,
            Height = 1,
            Slots = new[]
            {
                Slot(0, 0, Self, lastSeen: Now),
                Slot(1, 0, new MachineId(0x21u), lastSeen: Now - TimeSpan.FromDays(6)),
            },
        }));
        var store = NewStore();

        store.EnsurePeer(Self, new MachineId(0x99u), "pc-z", id => id == new MachineId(0x21u))
            .Kind.ShouldBe(PeerPlacementKind.NoRoom);

        LastSeenInFile(new MachineId(0x21u)).ShouldBe(Now);
    }

    [Fact]
    public void Save_PlacingTheWaitingPeer_StopsItFromMoving()
    {
        var store = NewStore();
        var live = new HashSet<MachineId> { new(1u), new(2u) };
        store.EnsurePeer(Self, new MachineId(1u), "pc-b", live.Contains);
        store.EnsurePeer(Self, new MachineId(2u), "pc-b", live.Contains);

        // The user keeps both where they are; then the old session goes.
        store.Save(store.Current, store.Snapshot().Revision);
        live.Remove(new MachineId(1u));

        store.EnsurePeer(Self, new MachineId(2u), "pc-b", live.Contains).Kind.ShouldBe(PeerPlacementKind.AlreadyPresent);
        store.Current.At(2, 0).ShouldBe(new MachineId(2u));
    }

    [Fact]
    public void WaitingPeer_RemovedFromTheLayout_DoesNotMoveAfterItIsPlacedAgain()
    {
        var store = NewStore();
        var live = new HashSet<MachineId> { new(1u), new(2u) };
        store.EnsurePeer(Self, new MachineId(1u), "pc-b", live.Contains);
        store.EnsurePeer(Self, new MachineId(2u), "pc-b", live.Contains);

        // The user removes both; 2 comes back first and takes (1,0) as a
        // plain new machine, then 1 waits beside it at (2,0).
        store.Save(MachineMatrix.Empty(4, 4).WithSlot(0, 0, Self), store.Snapshot().Revision);
        store.EnsurePeer(Self, new MachineId(2u), "pc-b", live.Contains).Kind.ShouldBe(PeerPlacementKind.PlacedEmpty);
        store.EnsurePeer(Self, new MachineId(1u), "pc-b", live.Contains);
        live.Remove(new MachineId(1u));

        // 2 left the layout, so whether it waited before is forgotten.
        store.EnsurePeer(Self, new MachineId(2u), "pc-b", live.Contains).Kind.ShouldBe(PeerPlacementKind.AlreadyPresent);
        store.Current.At(1, 0).ShouldBe(new MachineId(2u));
    }

    [Fact]
    public void StaleSave_ThatNeverShowedTheWaitingPeer_LetsItMoveLater()
    {
        var store = NewStore();
        var live = new HashSet<MachineId> { new(1u) };
        store.EnsurePeer(Self, new MachineId(1u), "pc-b", live.Contains);
        var editorBase = store.Snapshot();
        live.Add(new MachineId(2u));
        store.EnsurePeer(Self, new MachineId(2u), "pc-b", live.Contains);

        store.Save(editorBase.Matrix, editorBase.Revision).Outcome.ShouldBe(MatrixSaveOutcome.Merged);
        live.Remove(new MachineId(1u));

        store.EnsurePeer(Self, new MachineId(2u), "pc-b", live.Contains).Kind.ShouldBe(PeerPlacementKind.MovedToSameName);
        store.Current.At(1, 0).ShouldBe(new MachineId(2u));
        store.Current.Slots.Count.ShouldBe(2);
    }
}
