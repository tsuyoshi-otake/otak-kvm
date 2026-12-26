using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Ipc;

namespace OtakKvm.Service.Tests;

/// <summary>
/// Saving the App's layout while peers connect (#12). The App sends the
/// revision its edit started from; peers placed since then survive the
/// save, a save from a layout the Service no longer knows changes nothing,
/// and a failed write changes nothing either.
/// </summary>
public sealed class MatrixStoreSaveTests : IDisposable
{
    private static readonly MachineId Self = new(0xA0000001u);
    private static readonly MachineId PeerB = new(0x1u);
    private static readonly MachineId PeerBAgain = new(0x2u);
    private static readonly MachineId PeerC = new(0x4u);
    private static readonly MachineId Offline = new(0x3u);

    private readonly string _root;
    private readonly string _path;
    private bool _failWrites;

    public MatrixStoreSaveTests()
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

    private MatrixStore NewStore(ILogger? log = null) =>
        new(_path, log, TimeProvider.System, p => _failWrites
            ? throw new IOException("The disk is full.")
            : new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.None));

    private static MachineMatrix Layout(int width, int height, params (int X, int Y, MachineId Id)[] slots)
    {
        var matrix = MachineMatrix.Empty(width, height);
        foreach (var (x, y, id) in slots)
        {
            matrix = matrix.WithSlot(x, y, id);
        }

        return matrix;
    }

    [Fact]
    public void Save_FromTheCurrentRevision_IsStoredAsSent_WithANewRevision()
    {
        var store = NewStore();
        var before = store.Snapshot().Revision;
        var edit = Layout(4, 4, (0, 0, Self), (1, 1, Offline));

        var result = store.Save(edit, before);

        result.ShouldBe(new MatrixSave(MatrixSaveOutcome.Saved, before + 1, 0, 0));
        store.Snapshot().ShouldBe(new MatrixRevision(edit, before + 1));
        NewStore().Current.At(1, 1).ShouldBe(Offline);
    }

    [Fact]
    public void Save_FromBeforeAPeerConnected_KeepsThatPeerInItsSlot()
    {
        var store = NewStore();
        store.Save(Layout(4, 4, (0, 0, Self)), store.Snapshot().Revision);
        var editStart = store.Snapshot().Revision;
        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected).Kind.ShouldBe(PeerPlacementKind.PlacedEmpty); // (1,0)

        var result = store.Save(Layout(4, 4, (0, 0, Self), (2, 0, Offline)), editStart);

        result.Outcome.ShouldBe(MatrixSaveOutcome.Merged);
        (result.Kept, result.Dropped).ShouldBe((1, 0));
        store.Current.At(1, 0).ShouldBe(PeerB);
        store.Current.At(2, 0).ShouldBe(Offline);
        store.NameOf(PeerB).ShouldBe("pc-b");
        result.Revision.ShouldBe(store.Snapshot().Revision);
        NewStore().Current.At(1, 0).ShouldBe(PeerB);
    }

    [Fact]
    public void Save_FromBeforeAReconnect_PutsTheNewIdWhereTheEditMovedTheOldOne()
    {
        var store = NewStore();
        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected); // Self (0,0), PeerB (1,0)
        var editStart = store.Snapshot().Revision;
        store.EnsurePeer(Self, PeerBAgain, "PC-B", NoneConnected).Kind.ShouldBe(PeerPlacementKind.ReplacedSameName);

        // The user moved pc-b down a row; meanwhile it reconnected under a new id.
        var result = store.Save(Layout(4, 4, (0, 0, Self), (0, 1, PeerB)), editStart);

        result.Outcome.ShouldBe(MatrixSaveOutcome.Merged);
        store.Current.At(0, 1).ShouldBe(PeerBAgain);
        store.Current.At(1, 0).ShouldBe(MachineId.None);
        store.Current.Slots.Values.ShouldNotContain(PeerB);
        store.NameOf(PeerBAgain).ShouldBe("PC-B");
    }

    [Fact]
    public void Save_FromBeforeAPeerConnected_WhenTheEditUsedItsSlot_TakesTheFirstEmptySlot()
    {
        var store = NewStore();
        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected);
        var editStart = store.Snapshot().Revision;
        store.EnsurePeer(Self, PeerC, "pc-c", NoneConnected); // (2,0)

        var result = store.Save(Layout(4, 4, (0, 0, Self), (1, 0, PeerB), (2, 0, Offline)), editStart);

        result.Outcome.ShouldBe(MatrixSaveOutcome.Merged);
        store.Current.At(2, 0).ShouldBe(Offline);
        store.Current.At(3, 0).ShouldBe(PeerC);
    }

    [Fact]
    public void Save_FromBeforeAPeerConnected_WithNoRoom_DropsItAndSaysSo()
    {
        var store = NewStore();
        store.Save(Layout(2, 1, (0, 0, Self)), store.Snapshot().Revision);
        var editStart = store.Snapshot().Revision;
        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected); // (1,0)
        var edit = Layout(2, 1, (0, 0, Self), (1, 0, Offline));

        var result = store.Save(edit, editStart);

        result.Outcome.ShouldBe(MatrixSaveOutcome.Merged);
        (result.Kept, result.Dropped).ShouldBe((0, 1));
        store.Current.ShouldBe(edit);
    }

    [Fact]
    public void Save_OfASmallerLayout_PlacesAPeerConnectedMeanwhileInsideIt()
    {
        var store = NewStore();
        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected); // (1,0)
        var editStart = store.Snapshot().Revision;
        store.EnsurePeer(Self, PeerC, "pc-c", NoneConnected); // (2,0), outside 2x2

        var result = store.Save(Layout(2, 2, (0, 0, Self), (1, 0, PeerB)), editStart);

        result.Outcome.ShouldBe(MatrixSaveOutcome.Merged);
        (result.Kept, result.Dropped).ShouldBe((1, 0));
        store.Current.At(0, 1).ShouldBe(PeerC);
    }

    [Fact]
    public void Save_OfAnEditThatAlreadyHoldsThePeer_KeepsItWhereTheEditPutIt()
    {
        var store = NewStore();
        var editStart = store.Snapshot().Revision;
        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected); // (1,0)
        var edit = Layout(4, 4, (0, 0, Self), (2, 2, PeerB));

        var result = store.Save(edit, editStart);

        result.Outcome.ShouldBe(MatrixSaveOutcome.Saved);
        store.Current.ShouldBe(edit);
    }

    [Fact]
    public void Save_FromBeforeSeveralPeersConnected_PlacesThemInReadingOrder()
    {
        // Six peers connect after the editor opened, and the edit uses every
        // slot they got: they fill the free slots in the order of their own.
        var store = NewStore();
        store.Save(Layout(4, 4, (0, 0, Self)), store.Snapshot().Revision);
        var editStart = store.Snapshot().Revision;
        (int X, int Y)[] used = [(1, 0), (2, 0), (3, 0), (0, 1), (1, 1), (2, 1)];
        (int X, int Y)[] free = [(3, 1), (0, 2), (1, 2), (2, 2), (3, 2), (0, 3)];
        var edit = Layout(4, 4, (0, 0, Self));
        for (var i = 0; i < used.Length; i++)
        {
            var placement = store.EnsurePeer(Self, new MachineId(0x10u + (uint)i), $"pc-{i}", NoneConnected);
            (placement.X, placement.Y).ShouldBe(used[i]);
            edit = edit.WithSlot(used[i].X, used[i].Y, new MachineId(0x20u + (uint)i));
        }

        store.Save(edit, editStart).Kept.ShouldBe(used.Length);

        free.Select(slot => store.Current.At(slot.X, slot.Y))
            .ShouldBe(Enumerable.Range(0, free.Length).Select(i => new MachineId(0x10u + (uint)i)));
    }

    [Fact]
    public void Save_NamesInTheEdit_AreUsedOnlyForMachinesInItWithoutAStoredName()
    {
        var store = NewStore();
        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected);

        store.Save(
            Layout(4, 4, (0, 0, Self), (1, 0, PeerB), (2, 0, Offline)),
            store.Snapshot().Revision,
            new Dictionary<MachineId, string> { [PeerB] = "an older name", [Offline] = "pc-x", [PeerC] = "not in the edit" });

        foreach (var current in new[] { store, NewStore() })
        {
            current.NameOf(PeerB).ShouldBe("pc-b");
            current.NameOf(Offline).ShouldBe("pc-x");
            current.NameOf(PeerC).ShouldBeNull();
        }
    }

    [Fact]
    public void Save_FromAnOlderRevision_StillRemovesWhatTheUserRemoved()
    {
        var store = NewStore();
        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected); // (1,0)
        var editStart = store.Snapshot().Revision;
        store.EnsurePeer(Self, PeerC, "pc-c", NoneConnected); // (2,0)

        var result = store.Save(Layout(4, 4, (0, 0, Self)), editStart);

        result.Outcome.ShouldBe(MatrixSaveOutcome.Merged);
        store.Current.Slots.Values.ShouldNotContain(PeerB);
        store.NameOf(PeerB).ShouldBeNull();
        store.Current.At(2, 0).ShouldBe(PeerC);
    }

    [Fact]
    public void Save_FromAnOlderRevision_WithNothingPlacedSince_IsSaved()
    {
        var store = NewStore();
        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected);
        var editStart = store.Snapshot().Revision;
        store.EnsurePeer(Self, PeerB, "pc-b2", NoneConnected); // only the name changes

        var result = store.Save(Layout(4, 4, (0, 0, Self), (3, 3, PeerB)), editStart);

        result.Outcome.ShouldBe(MatrixSaveOutcome.Saved);
        store.Current.At(3, 3).ShouldBe(PeerB);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void Save_WithoutAKnownRevision_IsStale_AndChangesNothing(long baseRevision)
    {
        var store = NewStore();
        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected);
        var before = store.Snapshot();
        var bytes = File.ReadAllBytes(_path);

        var result = store.Save(Layout(4, 4, (0, 0, Self)), baseRevision);

        result.ShouldBe(new MatrixSave(MatrixSaveOutcome.Stale, before.Revision, 0, 0));
        store.Snapshot().ShouldBe(before);
        File.ReadAllBytes(_path).ShouldBe(bytes);
    }

    [Fact]
    public void Save_WithARevisionFromAnotherInstance_IsStale()
    {
        var first = NewStore();
        var second = NewStore(); // a Service restart

        second.Save(Layout(4, 4, (0, 0, Self)), first.Snapshot().Revision).Outcome.ShouldBe(MatrixSaveOutcome.Stale);
    }

    [Fact]
    public void Save_FromBeyondTheHistory_IsStale_ButFromItsOldestEntryMerges()
    {
        var store = NewStore();
        var tooOld = store.Snapshot().Revision;
        for (var i = 0; i < MatrixStore.HistoryDepth; i++)
        {
            store.Save(Layout(4, 4, (0, 0, Self), (i % 4, 1 + (i / 4 % 3), Offline)), store.Snapshot().Revision);
        }

        var oldest = store.Snapshot().Revision - (MatrixStore.HistoryDepth - 1);

        store.Save(Layout(4, 4, (0, 0, Self)), tooOld).Outcome.ShouldBe(MatrixSaveOutcome.Stale);
        store.Save(Layout(4, 4, (0, 0, Self)), oldest).Outcome.ShouldBe(MatrixSaveOutcome.Saved);
    }

    [Fact]
    public void Save_WhenTheFileCannotBeWritten_ChangesNothing_SoSavingAgainWorks()
    {
        var store = NewStore();
        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected);
        var before = store.Snapshot();
        var bytes = File.ReadAllBytes(_path);
        var edit = Layout(4, 4, (0, 0, Self), (2, 2, PeerB));
        _failWrites = true;

        var result = store.Save(edit, before.Revision);

        result.ShouldBe(new MatrixSave(MatrixSaveOutcome.WriteFailed, before.Revision, 0, 0));
        store.Snapshot().ShouldBe(before);
        File.ReadAllBytes(_path).ShouldBe(bytes);

        _failWrites = false;
        store.Save(edit, before.Revision).Outcome.ShouldBe(MatrixSaveOutcome.Saved);
        NewStore().Current.At(2, 2).ShouldBe(PeerB);
    }

    [Fact]
    public void Placement_WhenTheFileCannotBeWritten_StillPlaces_AndTheNextConnectWritesIt()
    {
        var log = new DiagnosticLogCapture<MatrixStore>();
        var store = NewStore(log);
        _failWrites = true;

        var placement = Should.NotThrow(() => store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected));

        placement.Kind.ShouldBe(PeerPlacementKind.PlacedEmpty);
        store.Current.At(1, 0).ShouldBe(PeerB);
        File.Exists(_path).ShouldBeFalse();
        log.WithId(KvmLogEvents.MatrixFailed.Id).ShouldHaveSingleItem().Prop<string>("Operation").ShouldBe("Write");

        _failWrites = false;
        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected).Kind.ShouldBe(PeerPlacementKind.AlreadyPresent);

        var reloaded = NewStore();
        reloaded.Current.At(1, 0).ShouldBe(PeerB);
        reloaded.NameOf(PeerB).ShouldBe("pc-b");
    }

    [Fact]
    public void UnchangedPlacement_AfterASuccessfulWrite_DoesNotWriteAgain()
    {
        var store = NewStore();
        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected);
        var revision = store.Snapshot().Revision;
        File.Delete(_path);

        store.EnsurePeer(Self, PeerB, "pc-b", NoneConnected);

        File.Exists(_path).ShouldBeFalse();
        store.Snapshot().Revision.ShouldBe(revision);
    }
}
