using System.Collections.Immutable;
using OtakKvm.Core;
using OtakKvm.Service;

namespace OtakKvm.Service.Tests;

/// <summary>
/// Auto-placement of connecting peers. MWB peers present a different
/// MachineId on every handshake, so placement must key on the display name
/// or the matrix fills with unreachable ghosts (observed: 15 ghost slots
/// for two real machines, leaving no room for the live session).
/// </summary>
public sealed class MatrixStoreTests : IDisposable
{
    private static readonly MachineId Self = new(0xA0000001u);
    private readonly string _root;
    private readonly string _path;

    public MatrixStoreTests()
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

    private static bool NoneConnected(MachineId _) => false;

    [Fact]
    public void FirstPeer_AnchorsSelfAndTakesFirstEmptySlot()
    {
        var store = new MatrixStore(_path);

        var placement = store.EnsurePeer(Self, new MachineId(0x1u), "pc-b", NoneConnected);

        placement.Kind.ShouldBe(PeerPlacementKind.PlacedEmpty);
        store.Current.At(0, 0).ShouldBe(Self);
        store.Current.At(1, 0).ShouldBe(new MachineId(0x1u));
        store.NameOf(new MachineId(0x1u)).ShouldBe("pc-b");
    }

    [Fact]
    public void ReconnectWithNewId_ReplacesSameNamedSlotInPlace()
    {
        var store = new MatrixStore(_path);
        store.EnsurePeer(Self, new MachineId(0x1u), "pc-b", NoneConnected);

        var placement = store.EnsurePeer(Self, new MachineId(0x2u), "PC-B", NoneConnected);

        placement.Kind.ShouldBe(PeerPlacementKind.ReplacedSameName);
        placement.Replaced.ShouldBe(new MachineId(0x1u));
        store.Current.At(1, 0).ShouldBe(new MachineId(0x2u));
        store.Current.Slots.Count.ShouldBe(2);
        store.NameOf(new MachineId(0x1u)).ShouldBeNull();
    }

    [Fact]
    public void AlreadyPlacedPeer_IsLeftWhereTheUserPutIt()
    {
        var store = new MatrixStore(_path);
        store.Save(MachineMatrix.Empty(4, 4).WithSlot(0, 0, Self).WithSlot(2, 1, new MachineId(0x5u)), store.Snapshot().Revision);

        var placement = store.EnsurePeer(Self, new MachineId(0x5u), "pc-e", NoneConnected);

        placement.Kind.ShouldBe(PeerPlacementKind.AlreadyPresent);
        store.Current.At(2, 1).ShouldBe(new MachineId(0x5u));
        store.NameOf(new MachineId(0x5u)).ShouldBe("pc-e");
    }

    [Fact]
    public void LegacyNamelessGhost_IsReusedBeforeAFartherEmptySlot()
    {
        // matrix.json written before names were persisted: self + ghosts.
        File.WriteAllText(_path, """
            {"Width":4,"Height":4,"Slots":[
              {"X":0,"Y":0,"MachineId":2684354561},
              {"X":1,"Y":0,"MachineId":111},
              {"X":2,"Y":0,"MachineId":222}]}
            """);
        var store = new MatrixStore(_path);

        var placement = store.EnsurePeer(Self, new MachineId(0x9u), "pc-b", NoneConnected);

        placement.Kind.ShouldBe(PeerPlacementKind.ReplacedStale);
        placement.Replaced.ShouldBe(new MachineId(111u));
        (placement.X, placement.Y).ShouldBe((1, 0));
        store.Current.At(1, 0).ShouldBe(new MachineId(0x9u));
    }

    [Fact]
    public void ConnectedNamelessPeer_IsNotEvicted()
    {
        File.WriteAllText(_path, """
            {"Width":4,"Height":4,"Slots":[
              {"X":0,"Y":0,"MachineId":2684354561},
              {"X":1,"Y":0,"MachineId":111}]}
            """);
        var store = new MatrixStore(_path);

        var placement = store.EnsurePeer(
            Self, new MachineId(0x9u), "pc-c", id => id == new MachineId(111u));

        placement.Kind.ShouldBe(PeerPlacementKind.PlacedEmpty);
        store.Current.At(1, 0).ShouldBe(new MachineId(111u));
        store.Current.At(2, 0).ShouldBe(new MachineId(0x9u));
    }

    [Fact]
    public void OfflineNamedPeer_KeepsItsSlot()
    {
        var store = new MatrixStore(_path);
        store.EnsurePeer(Self, new MachineId(0x1u), "pc-b", NoneConnected);

        var placement = store.EnsurePeer(Self, new MachineId(0x2u), "pc-c", NoneConnected);

        placement.Kind.ShouldBe(PeerPlacementKind.PlacedEmpty);
        store.Current.At(1, 0).ShouldBe(new MachineId(0x1u));
        store.Current.At(2, 0).ShouldBe(new MachineId(0x2u));
    }

    [Fact]
    public void FullMatrixOfNamedPeers_ReportsNoRoom()
    {
        var store = new MatrixStore(_path);
        store.Save(new MachineMatrix(2, 1, ImmutableDictionary<(int, int), MachineId>.Empty
            .Add((0, 0), Self)), store.Snapshot().Revision);
        store.EnsurePeer(Self, new MachineId(0x1u), "pc-b", NoneConnected);

        var placement = store.EnsurePeer(Self, new MachineId(0x2u), "pc-c", NoneConnected);

        placement.Kind.ShouldBe(PeerPlacementKind.NoRoom);
        store.Current.At(1, 0).ShouldBe(new MachineId(0x1u));
    }

    [Fact]
    public void Names_SurviveReload()
    {
        var store = new MatrixStore(_path);
        store.EnsurePeer(Self, new MachineId(0x1u), "pc-b", NoneConnected);

        var reloaded = new MatrixStore(_path);

        reloaded.NameOf(new MachineId(0x1u)).ShouldBe("pc-b");
        reloaded.EnsurePeer(Self, new MachineId(0x3u), "pc-b", NoneConnected)
            .Kind.ShouldBe(PeerPlacementKind.ReplacedSameName);
    }

    [Fact]
    public void UserSave_KeepsNamesOfMachinesStillInTheLayout()
    {
        var store = new MatrixStore(_path);
        store.EnsurePeer(Self, new MachineId(0x1u), "pc-b", NoneConnected);

        // UI moves pc-b below self.
        store.Save(MachineMatrix.Empty(4, 4).WithSlot(0, 0, Self).WithSlot(0, 1, new MachineId(0x1u)), store.Snapshot().Revision);

        store.NameOf(new MachineId(0x1u)).ShouldBe("pc-b");
        new MatrixStore(_path).NameOf(new MachineId(0x1u)).ShouldBe("pc-b");
    }

    [Fact]
    public void NewInstallation_StartsWithAnEmptyFourByFourLayout()
    {
        var layout = new MatrixStore(_path).Current;

        (layout.Width, layout.Height).ShouldBe((4, 4));
        layout.Slots.ShouldBeEmpty();
    }

    [Fact]
    public void FilePath_IsTheGivenFile_AndMatrixJsonInProgramDataByDefault()
    {
        new MatrixStore(_path).FilePath.ShouldBe(_path);

        // Opening the default store only reads; nothing is written before a
        // peer is placed or a layout is saved.
        new MatrixStore().FilePath.ShouldBe(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "otak-kvm", "matrix.json"));
    }

    [Fact]
    public void RenamedPc_GetsItsNewName()
    {
        var store = new MatrixStore(_path);
        store.EnsurePeer(Self, new MachineId(0x1u), "pc-b", NoneConnected);

        store.EnsurePeer(Self, new MachineId(0x1u), "den-pc", NoneConnected)
            .Kind.ShouldBe(PeerPlacementKind.AlreadyPresent);

        store.NameOf(new MachineId(0x1u)).ShouldBe("den-pc");
        new MatrixStore(_path).NameOf(new MachineId(0x1u)).ShouldBe("den-pc");
    }

    [Fact]
    public void BlankDisplayName_CountsAsNoName()
    {
        var store = new MatrixStore(_path);
        store.EnsurePeer(Self, new MachineId(0x1u), "  ", NoneConnected);
        store.NameOf(new MachineId(0x1u)).ShouldBeNull();

        // A nameless machine that is offline gives its slot up; a named one would keep it.
        var placement = store.EnsurePeer(Self, new MachineId(0x2u), "pc-c", NoneConnected);

        placement.Kind.ShouldBe(PeerPlacementKind.ReplacedStale);
        placement.Replaced.ShouldBe(new MachineId(0x1u));
    }

    [Fact]
    public void SelfAndNone_AreIgnored()
    {
        var store = new MatrixStore(_path);

        store.EnsurePeer(Self, Self, "me", NoneConnected).Kind.ShouldBe(PeerPlacementKind.Ignored);
        store.EnsurePeer(Self, MachineId.None, "x", NoneConnected).Kind.ShouldBe(PeerPlacementKind.Ignored);
        store.Current.Slots.ShouldBeEmpty();
    }
}
