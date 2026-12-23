using System.Text.Json;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.Service.Tests;

/// <summary>
/// getMatrix / saveMatrix over the real client and pipe (#12): the layout
/// travels with its revision, every save answers with an outcome the App
/// can act on, and every save is logged as 4004.
/// </summary>
public sealed class MatrixIpcHandlerTests : IDisposable
{
    private static readonly MachineId Self = new(0xA0000001u);
    private static readonly MachineId PeerB = new(0x1u);
    private static readonly MachineId Offline = new(0x3u);

    private readonly string _root;
    private readonly MatrixStore _store;
    private readonly DiagnosticLogCapture<MatrixIpcHandler> _log = new();
    private readonly List<IPeer> _live = [];
    private readonly MatrixIpcHandler _handler;

    public MatrixIpcHandlerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "otak-kvm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _store = new MatrixStore(Path.Combine(_root, "matrix.json"));
        _handler = new MatrixIpcHandler(_store, Self, "MYPC", () => _live, _log);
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

    private async Task<T> OverThePipeAsync<T>(Func<OtakKvmServiceClient, Task<T>> call)
    {
        var pipe = $"otak-kvm-test-{Guid.NewGuid():N}";
        await using var server = new NdjsonRpcServer(pipe);
        server.RegisterMethod<MatrixSnapshot>("getMatrix", _handler.GetAsync);
        server.RegisterMethod<MatrixSaveResult>("saveMatrix", _handler.SaveAsync);
        server.Start();
        await using var client = await OtakKvmServiceClient.ConnectAsync(TimeSpan.FromSeconds(5), pipeName: pipe);
        return await call(client);
    }

    private static Task<MatrixSaveResult> SaveRawAsync(MatrixIpcHandler handler, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return handler.SaveAsync(doc.RootElement.Clone(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Get_ReturnsTheLayoutWithNamesAndItsRevision()
    {
        _store.EnsurePeer(Self, PeerB, "pc-b", _ => false);
        _store.Save(_store.Current.WithSlot(2, 0, Offline), _store.Snapshot().Revision);
        _live.Add(new DiagnosticStubPeer(PeerB, "pc-b-live"));

        var layout = await OverThePipeAsync(c => c.GetMatrixAsync(TestContext.Current.CancellationToken));

        layout.Revision.ShouldBe(_store.Snapshot().Revision);
        layout.Slots.Select(s => (s.X, s.Y, s.MachineId, s.DisplayName, s.IsSelf)).ShouldBe(
        [
            (0, 0, Self.Value, "MYPC", true),
            (1, 0, PeerB.Value, "pc-b-live", false),
            (2, 0, Offline.Value, "0x00000003", false),
        ]);
    }

    [Fact]
    public async Task Save_FromTheRevisionItRead_IsSaved_AndLogged()
    {
        var read = await OverThePipeAsync(c => c.GetMatrixAsync(TestContext.Current.CancellationToken));
        var edit = new MatrixSnapshot(3, 1, [new MatrixSlot(0, 0, Self.Value, "MYPC", true), new MatrixSlot(2, 0, Offline.Value, "NAS", false)], read.Revision);

        var result = await OverThePipeAsync(c => c.SaveMatrixAsync(edit, TestContext.Current.CancellationToken));

        result.ParsedOutcome.ShouldBe(MatrixSaveOutcome.Saved);
        result.Revision.ShouldBe(_store.Snapshot().Revision);
        result.Revision.ShouldNotBe(read.Revision);
        _store.Current.At(2, 0).ShouldBe(Offline);
        var entry = _log.WithId(KvmLogEvents.MatrixSaved.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Prop<string>("Outcome").ShouldBe("Saved");
        entry.Prop<long>("BaseRevision").ShouldBe(read.Revision);
        entry.Prop<long>("Revision").ShouldBe(result.Revision);
        entry.Prop<int>("SlotCount").ShouldBe(2);
    }

    [Fact]
    public async Task Save_OfAPcPutBackIntoTheLayout_KeepsItsName_AndItsSlot()
    {
        var newcomer = new MachineId(0x9u);
        _store.EnsurePeer(Self, PeerB, "pc-b", _ => true);
        await SaveEditAsync(new MatrixSlot(0, 0, Self.Value, "MYPC", true));

        await SaveEditAsync(
            new MatrixSlot(0, 0, Self.Value, "MYPC", true), new MatrixSlot(1, 0, PeerB.Value, "pc-b", false));

        var layout = await OverThePipeAsync(c => c.GetMatrixAsync(TestContext.Current.CancellationToken));
        layout.Slots.Single(s => s.MachineId == PeerB.Value).DisplayName.ShouldBe("pc-b");
        _store.EnsurePeer(Self, newcomer, "pc-c", _ => false);
        _store.Current.At(1, 0).ShouldBe(PeerB, "a named machine keeps its slot while it is offline");
        _store.NameOf(Self).ShouldBeNull("this PC's name is not the matrix's to store");
    }

    [Fact]
    public async Task Save_OfAMachineShownByItsId_StoresNoName_AndNeverReplacesAStoredOne()
    {
        _store.EnsurePeer(Self, PeerB, "pc-b", _ => true);

        await SaveEditAsync(
            new MatrixSlot(0, 0, Self.Value, "MYPC", true),
            new MatrixSlot(1, 0, PeerB.Value, "an older name", false),
            new MatrixSlot(2, 0, Offline.Value, "0x00000003", false));

        _store.NameOf(PeerB).ShouldBe("pc-b");
        _store.NameOf(Offline).ShouldBeNull();
    }

    private async Task SaveEditAsync(params MatrixSlot[] slots)
    {
        var edit = new MatrixSnapshot(4, 4, slots, _store.Snapshot().Revision);
        var result = await OverThePipeAsync(c => c.SaveMatrixAsync(edit, TestContext.Current.CancellationToken));
        result.ParsedOutcome.ShouldBe(MatrixSaveOutcome.Saved);
    }

    [Fact]
    public async Task Save_FromBeforeAPeerConnected_IsMerged_WithTheCounts()
    {
        var read = await OverThePipeAsync(c => c.GetMatrixAsync(TestContext.Current.CancellationToken));
        _store.EnsurePeer(Self, PeerB, "pc-b", _ => false);
        var edit = new MatrixSnapshot(4, 4, [new MatrixSlot(0, 0, Self.Value, "MYPC", true)], read.Revision);

        var result = await OverThePipeAsync(c => c.SaveMatrixAsync(edit, TestContext.Current.CancellationToken));

        result.ParsedOutcome.ShouldBe(MatrixSaveOutcome.Merged);
        _store.Current.Slots.Values.ShouldContain(PeerB);
        var entry = _log.WithId(KvmLogEvents.MatrixSaved.Id).ShouldHaveSingleItem();
        (entry.Prop<int>("Kept"), entry.Prop<int>("Dropped")).ShouldBe((1, 0));
    }

    [Fact]
    public async Task Save_WithoutARevision_IsStale_AndChangesNothing()
    {
        var before = _store.Snapshot();

        var result = await SaveRawAsync(_handler, """{"layout":{"width":1,"height":1,"slots":[]}}""");

        result.ParsedOutcome.ShouldBe(MatrixSaveOutcome.Stale);
        result.Revision.ShouldBe(before.Revision);
        _store.Snapshot().ShouldBe(before);
        _log.WithId(KvmLogEvents.MatrixSaved.Id).ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Information);
    }

    [Theory]
    [InlineData("""{}""", "no layout")]
    [InlineData("""{"layout":{"height":1}}""", "Width")]
    [InlineData("""{"layout":{"width":2,"height":1,"slots":[{"x":0,"y":0,"machineId":1},{"x":0,"y":0,"machineId":2}]}}""", "(0,0)")]
    [InlineData("""{"layout":{"width":2,"height":1,"slots":[{"x":0,"y":0,"machineId":1},{"x":1,"y":0,"machineId":1}]}}""", "more than one slot")]
    [InlineData("""{"layout":{"width":1,"height":1,"slots":[{"x":3,"y":0,"machineId":1}]}}""", "outside")]
    [InlineData("""{"layout":{"width":"wide","height":1}}""", "")]
    [InlineData("""{"layout":{"width":1,"height":1,"slots":{}}}""", "")]
    public async Task Save_MalformedLayout_IsInvalid_WithTheReason_AndChangesNothing(string json, string reason)
    {
        var before = _store.Snapshot();

        var result = await SaveRawAsync(_handler, json);

        result.ParsedOutcome.ShouldBe(MatrixSaveOutcome.Invalid);
        result.Detail.ShouldNotBeNullOrWhiteSpace();
        result.Detail.ShouldContain(reason);
        result.Revision.ShouldBe(before.Revision);
        _store.Snapshot().ShouldBe(before);
        var entry = _log.WithId(KvmLogEvents.MatrixSaved.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Outcome").ShouldBe("Invalid");
        entry.Exception.ShouldNotBeNull();
    }

    [Fact]
    public async Task Save_WithoutParameters_IsInvalid()
    {
        var result = await _handler.SaveAsync(null, TestContext.Current.CancellationToken);

        result.ParsedOutcome.ShouldBe(MatrixSaveOutcome.Invalid);
    }

    [Fact]
    public async Task Save_WhenTheFileCannotBeWritten_IsWriteFailed_AndLoggedAsAWarning()
    {
        var store = new MatrixStore(
            Path.Combine(_root, "locked.json"), null, TimeProvider.System, _ => throw new IOException("The disk is full."));
        var handler = new MatrixIpcHandler(store, Self, "MYPC", () => _live, _log);
        var revision = store.Snapshot().Revision;

        var result = await SaveRawAsync(handler, """{"layout":{"width":1,"height":1,"slots":[],"revision":""" + revision + "}}");

        result.ParsedOutcome.ShouldBe(MatrixSaveOutcome.WriteFailed);
        result.Revision.ShouldBe(revision);
        var entry = _log.WithId(KvmLogEvents.MatrixSaved.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Outcome").ShouldBe("WriteFailed");
    }

    [Theory]
    [InlineData("Saved", MatrixSaveOutcome.Saved)]
    [InlineData("WriteFailed", MatrixSaveOutcome.WriteFailed)]
    [InlineData("saved", null)]
    [InlineData("1", null)]
    [InlineData("SomethingNewer", null)]
    public void Outcome_IsReadByExactName_AndAnUnknownOneIsNotTakenForAnother(string name, MatrixSaveOutcome? expected)
    {
        new MatrixSaveResult(name, 1).ParsedOutcome.ShouldBe(expected);
    }
}
