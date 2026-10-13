using System.Text.Json;
using OtakKvm.App.ViewModels;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.App.Tests;

/// <summary>
/// Behaviour of the 配置 (machine layout) editor against a fake Service:
/// what the palette offers, what a click on a cell does, when Save is
/// refused, and that unsaved edits survive reloads and auto refresh.
/// </summary>
public class MatrixViewModelTests
{
    private const uint SelfId = 1;
    private const uint LaptopId = 2;
    private const uint OfflineId = 3;

    /// <summary>
    /// A fake Service on a private pipe plus the App-side test seams
    /// (pipe override, prompt answer). Built inside the test method so the
    /// AsyncLocal seams apply to that test's async flow only.
    /// </summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly NdjsonRpcServer _server;
        private readonly IDisposable _pipeSeam;
        private readonly IDisposable _promptSeam;
        private bool _serverDisposed;
        private int _getMatrixCalls;
        private int _saveCalls;

        public Harness(bool serverRunning = true)
        {
            var pipe = $"otak-kvm-test-{Guid.NewGuid():N}";
            _server = new NdjsonRpcServer(pipe);

            _server.RegisterMethod<MatrixSnapshot>("getMatrix", async (_, _) =>
            {
                Interlocked.Increment(ref _getMatrixCalls);
                GetMatrixEntered?.TrySetResult();
                if (GetMatrixGate is { } gate)
                {
                    await gate.Task;
                }

                return Matrix;
            });
            _server.RegisterMethod<ServiceStatusSnapshot>("getState", (_, _) => Task.FromResult(State));
            _server.RegisterMethod<IReadOnlyList<PairedPeerSnapshot>>(
                "listPairedPeers", (_, _) => Task.FromResult(Paired));
            _server.RegisterMethod<MatrixSaveResult>("saveMatrix", (p, _) =>
            {
                Interlocked.Increment(ref _saveCalls);
                var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                Saved = p!.Value.GetProperty("layout").Deserialize<MatrixSnapshot>(web);
                OnSave?.Invoke();
                return Task.FromResult(SaveResult);
            });

            if (serverRunning)
            {
                _server.Start();
                TestPipe.WaitUntilListening(pipe);
            }
            else
            {
                _serverDisposed = true;
            }

            _pipeSeam = ServiceConnection.UsePipe(pipe);
            _promptSeam = UserPrompt.Use(request =>
            {
                Prompts.Add(request);
                return Task.FromResult(PromptAnswer);
            });
        }

        /// <summary>2x2: this PC at (0,0), LAPTOP at (1,0); a third paired PC is offline and unplaced. Revision 7.</summary>
        public MatrixSnapshot Matrix { get; set; } = new(
            2, 2, [new MatrixSlot(0, 0, SelfId, "MYPC", true), new MatrixSlot(1, 0, LaptopId, "LAPTOP", false)], Revision: 7);

        public ServiceStatusSnapshot State { get; set; } = new(
            SelfId, "MYPC", null, null, null, false,
            [new PeerSnapshot(LaptopId, "LAPTOP", "Native", "Connected")]);

        public IReadOnlyList<PairedPeerSnapshot> Paired { get; set; } =
            [new PairedPeerSnapshot(LaptopId, "LAPTOP", "fp2", 0), new PairedPeerSnapshot(OfflineId, "OFFLINE-NAS", "fp3", 0)];

        public MatrixSaveResult SaveResult { get; set; } = MatrixSaveResult.From(MatrixSaveOutcome.Saved, 8);

        /// <summary>Runs when a save arrives, before the answer; e.g. changes <see cref="Matrix"/> to what the Service stored.</summary>
        public Action? OnSave { get; set; }
        public bool PromptAnswer { get; set; }
        public List<PromptRequest> Prompts { get; } = [];
        public MatrixSnapshot? Saved { get; private set; }

        public TaskCompletionSource? GetMatrixEntered { get; set; }
        public TaskCompletionSource? GetMatrixGate { get; set; }

        public int GetMatrixCalls => Volatile.Read(ref _getMatrixCalls);
        public int SaveCalls => Volatile.Read(ref _saveCalls);

        public async Task StopServiceAsync()
        {
            if (!_serverDisposed)
            {
                _serverDisposed = true;
                await _server.DisposeAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _promptSeam.Dispose();
            _pipeSeam.Dispose();
            await StopServiceAsync();
        }
    }

    private static async Task<MatrixViewModel> LoadedAsync(Harness h)
    {
        var vm = new MatrixViewModel();
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.HasError.ShouldBeFalse(vm.ErrorMessage);
        vm.HasLayout.ShouldBeTrue();
        return vm;
    }

    private static MatrixCellViewModel CellAt(MatrixViewModel vm, int x, int y) =>
        vm.Cells.Single(c => c.X == x && c.Y == y);

    private static void Select(MatrixViewModel vm, uint machineId) =>
        vm.SelectedPaletteItem = vm.Palette.Single(i => i.MachineId == machineId);

    // ---- palette ----

    [Fact]
    public async Task Load_DefaultSelectionIsARealPc_NeverTheEmptyEntry()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);

        vm.SelectedPaletteItem.ShouldNotBeNull();
        vm.SelectedPaletteItem.IsEmptyEntry.ShouldBeFalse("the palette must not default to the erase entry");
        vm.SelectedPaletteItem.MachineId.ShouldBe(OfflineId, "the first PC that is not placed yet is selected");
        vm.SelectedLabel.ShouldBe("選択中: OFFLINE-NAS");
    }

    [Fact]
    public async Task Load_WhenEveryPcIsPlaced_DefaultsToTheFirstPc()
    {
        await using var h = new Harness();
        h.Paired = [new PairedPeerSnapshot(LaptopId, "LAPTOP", "fp2", 0)];
        var vm = await LoadedAsync(h);

        vm.SelectedPaletteItem.ShouldNotBeNull();
        vm.SelectedPaletteItem.IsEmptyEntry.ShouldBeFalse();
        vm.SelectedPaletteItem.MachineId.ShouldBe(SelfId);
        vm.SelectedLabel.ShouldBe("選択中: MYPC（この PC）");
    }

    [Fact]
    public async Task Assign_WithTheDefaultSelection_DoesNotEraseThePcInTheClickedCell()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);
        var occupied = CellAt(vm, 1, 0);
        occupied.MachineId.ShouldBe(LaptopId);

        vm.AssignSelectedCommand.Execute(occupied);

        occupied.MachineId.ShouldNotBe(0u, "the first click must place a PC, not erase one");
        occupied.MachineId.ShouldBe(OfflineId);
        occupied.DisplayName.ShouldBe("OFFLINE-NAS");
    }

    [Fact]
    public async Task Palette_ListsOfflinePairedPcs_AndNeverTheSamePcTwice()
    {
        await using var h = new Harness();
        // The self id and the connected peer also appear in the paired list.
        h.Paired =
        [
            new PairedPeerSnapshot(SelfId, "MYPC", "fp1", 0),
            new PairedPeerSnapshot(LaptopId, "LAPTOP", "fp2", 0),
            new PairedPeerSnapshot(OfflineId, "OFFLINE-NAS", "fp3", 0),
        ];
        var vm = await LoadedAsync(h);

        var pcs = vm.Palette.Where(i => !i.IsEmptyEntry).ToArray();
        pcs.Select(i => i.MachineId).ShouldBe(new[] { SelfId, LaptopId, OfflineId });
        pcs[0].IsSelf.ShouldBeTrue();
        pcs.Single(i => i.MachineId == LaptopId).Hint.ShouldBe("接続済み");
        pcs.Single(i => i.MachineId == OfflineId).Hint.ShouldBe("未接続");
        vm.Palette.Count(i => i.IsEmptyEntry).ShouldBe(1);
        vm.Palette.Last().IsEmptyEntry.ShouldBeTrue("the explicit erase entry comes after the PCs");
    }

    // ---- grid ----

    [Fact]
    public async Task Load_UsesTheSnapshotSize_AndFallsBackToFourByOneWhenItIsZero()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);
        (vm.Width, vm.Height, vm.Cells.Count).ShouldBe((2, 2, 4));

        h.Matrix = new MatrixSnapshot(0, 0, []);
        await vm.RefreshCommand.ExecuteAsync(null);
        (vm.Width, vm.Height, vm.Cells.Count).ShouldBe((4, 1, 4));
    }

    [Fact]
    public async Task Assign_MovesAPcThatIsAlreadyPlaced_SoItAppearsOnce()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);
        Select(vm, SelfId);

        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1));

        vm.Cells.Where(c => c.MachineId == SelfId).Select(c => (c.X, c.Y)).ShouldBe(new[] { (0, 1) });
        CellAt(vm, 0, 0).IsEmpty.ShouldBeTrue();
        CellAt(vm, 0, 1).IsSelf.ShouldBeTrue();
        vm.IsDirty.ShouldBeTrue();
    }

    [Fact]
    public async Task Assign_TheEmptyEntry_ClearsTheCell_OnlyWhenChosenExplicitly()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);
        vm.SelectedPaletteItem = vm.Palette.Single(i => i.IsEmptyEntry);

        vm.AssignSelectedCommand.Execute(CellAt(vm, 1, 0));

        CellAt(vm, 1, 0).IsEmpty.ShouldBeTrue();
        vm.IsDirty.ShouldBeTrue();
    }

    [Fact]
    public async Task Assign_PutTheLayoutBackAsLoaded_IsNotDirtyAnymore()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);
        Select(vm, SelfId);

        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1));
        vm.IsDirty.ShouldBeTrue();
        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 0));

        vm.IsDirty.ShouldBeFalse();
    }

    // ---- validation and save ----

    [Fact]
    public async Task Save_WithoutThisPc_IsRefusedWithAMessage_AndNothingIsSent()
    {
        await using var h = new Harness();
        h.Matrix = new MatrixSnapshot(2, 2, [new MatrixSlot(1, 0, LaptopId, "LAPTOP", false)]);
        var vm = await LoadedAsync(h);

        await vm.SaveCommand.ExecuteAsync(null);

        h.SaveCalls.ShouldBe(0);
        vm.HasValidationMessage.ShouldBeTrue();
        vm.ValidationMessage.ShouldContain("この PC");
        vm.HasError.ShouldBeFalse("a refused save is not a service failure");
    }

    [Fact]
    public async Task Save_WithAPcInTwoCells_IsRefusedWithAMessage_AndNothingIsSent()
    {
        await using var h = new Harness();
        h.Matrix = new MatrixSnapshot(2, 2,
        [
            new MatrixSlot(0, 0, SelfId, "MYPC", true),
            new MatrixSlot(1, 0, LaptopId, "LAPTOP", false),
            new MatrixSlot(0, 1, LaptopId, "LAPTOP", false),
        ]);
        var vm = await LoadedAsync(h);

        await vm.SaveCommand.ExecuteAsync(null);

        h.SaveCalls.ShouldBe(0);
        vm.ValidationMessage.ShouldContain("LAPTOP");
        vm.ValidationMessage.ShouldContain("複数");
    }

    [Fact]
    public async Task Save_ValidEdit_SendsTheLayout_ClearsDirty_AndReportsSuccess()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);
        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1)); // default selection: OFFLINE-NAS
        vm.IsDirty.ShouldBeTrue();

        await vm.SaveCommand.ExecuteAsync(null);

        h.SaveCalls.ShouldBe(1);
        h.Saved.ShouldNotBeNull();
        (h.Saved.Width, h.Saved.Height).ShouldBe((2, 2));
        h.Saved.Slots.Select(s => (s.X, s.Y, s.MachineId)).OrderBy(s => s.MachineId)
            .ShouldBe(new[] { (0, 0, SelfId), (1, 0, LaptopId), (0, 1, OfflineId) });
        h.Saved.Slots.Single(s => s.MachineId == SelfId).IsSelf.ShouldBeTrue();
        h.Saved.Revision.ShouldBe(7, "the revision the edit started from (#12)");
        vm.IsDirty.ShouldBeFalse();
        vm.HasSaveResult.ShouldBeTrue();
        vm.SaveResultMessage.ShouldContain("保存しました");
        vm.HasError.ShouldBeFalse();
    }

    [Fact]
    public async Task Save_Saved_TheNextSaveStartsFromTheStoredRevision()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);
        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1));
        await vm.SaveCommand.ExecuteAsync(null);
        var loads = h.GetMatrixCalls;

        vm.AssignSelectedCommand.Execute(CellAt(vm, 1, 1));
        await vm.SaveCommand.ExecuteAsync(null);

        h.Saved!.Revision.ShouldBe(8);
        h.GetMatrixCalls.ShouldBe(loads, "a plain save needs no reload");
    }

    [Fact]
    public async Task Save_Merged_ShowsWhatTheServiceStored_IncludingAPcThatConnectedMeanwhile()
    {
        await using var h = new Harness { SaveResult = MatrixSaveResult.From(MatrixSaveOutcome.Merged, 9) };
        var vm = await LoadedAsync(h);
        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1)); // OFFLINE-NAS
        h.OnSave = () => h.Matrix = new MatrixSnapshot(2, 2,
        [
            new MatrixSlot(0, 0, SelfId, "MYPC", true),
            new MatrixSlot(1, 0, LaptopId, "LAPTOP", false),
            new MatrixSlot(0, 1, OfflineId, "OFFLINE-NAS", false),
            new MatrixSlot(1, 1, 0x99u, "NEW-PC", false),
        ], Revision: 9);

        await vm.SaveCommand.ExecuteAsync(null);

        CellAt(vm, 1, 1).MachineId.ShouldBe(0x99u);
        CellAt(vm, 0, 1).MachineId.ShouldBe(OfflineId);
        vm.IsDirty.ShouldBeFalse();
        vm.HasError.ShouldBeFalse();
        vm.HasSaveResult.ShouldBeTrue();
        vm.SaveResultMessage.ShouldContain("接続した PC");

        vm.SelectedPaletteItem = vm.Palette.Single(i => i.IsEmptyEntry);
        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1));
        h.SaveResult = MatrixSaveResult.From(MatrixSaveOutcome.Saved, 10);
        await vm.SaveCommand.ExecuteAsync(null);
        h.Saved!.Revision.ShouldBe(9);
    }

    [Fact]
    public async Task Save_Stale_ReloadsTheLatestLayout_AndAsksToPlaceAgain()
    {
        await using var h = new Harness { SaveResult = MatrixSaveResult.From(MatrixSaveOutcome.Stale, 20) };
        var vm = await LoadedAsync(h);
        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1));
        h.OnSave = () => h.Matrix = new MatrixSnapshot(2, 2,
            [new MatrixSlot(0, 0, SelfId, "MYPC", true), new MatrixSlot(1, 1, LaptopId, "LAPTOP", false)], Revision: 20);

        await vm.SaveCommand.ExecuteAsync(null);

        vm.HasError.ShouldBeTrue();
        vm.IsLoadError.ShouldBeFalse();
        vm.ErrorTitle.ShouldBe("保存できませんでした");
        vm.ErrorMessage.ShouldContain("もう一度置いて保存");
        vm.HasSaveResult.ShouldBeFalse();
        vm.IsDirty.ShouldBeFalse();
        CellAt(vm, 1, 1).MachineId.ShouldBe(LaptopId);
        CellAt(vm, 0, 1).MachineId.ShouldBe(0u);

        h.SaveResult = MatrixSaveResult.From(MatrixSaveOutcome.Saved, 21);
        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1));
        await vm.SaveCommand.ExecuteAsync(null);
        h.Saved!.Revision.ShouldBe(20);
        vm.HasError.ShouldBeFalse();
    }

    [Fact]
    public async Task Save_Invalid_KeepsTheEditsAndShowsTheServicesReason()
    {
        await using var h = new Harness
        {
            SaveResult = MatrixSaveResult.From(MatrixSaveOutcome.Invalid, 7, "Slot (0,1) is listed more than once."),
        };
        var vm = await LoadedAsync(h);
        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1));

        await vm.SaveCommand.ExecuteAsync(null);

        h.SaveCalls.ShouldBe(1);
        vm.HasError.ShouldBeTrue();
        vm.IsLoadError.ShouldBeFalse("再試行 is for loading; the 保存 button repeats a save");
        vm.ErrorMessage.ShouldContain("Slot (0,1) is listed more than once.");
        vm.IsDirty.ShouldBeTrue();
        vm.HasSaveResult.ShouldBeFalse();
        CellAt(vm, 0, 1).MachineId.ShouldBe(OfflineId);
    }

    [Theory]
    [InlineData("WriteFailed", "書き込めませんでした")]
    [InlineData("SomethingNewer", "SomethingNewer")]
    public async Task Save_NotStored_KeepsTheEditsAndSaysWhy(string outcome, string shown)
    {
        await using var h = new Harness { SaveResult = new MatrixSaveResult(outcome, 7) };
        var vm = await LoadedAsync(h);
        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1));
        var loads = h.GetMatrixCalls;

        await vm.SaveCommand.ExecuteAsync(null);

        vm.HasError.ShouldBeTrue();
        vm.ErrorMessage.ShouldContain(shown);
        vm.IsDirty.ShouldBeTrue();
        vm.HasSaveResult.ShouldBeFalse();
        CellAt(vm, 0, 1).MachineId.ShouldBe(OfflineId);
        h.GetMatrixCalls.ShouldBe(loads);
    }

    // ---- reload and auto refresh versus unsaved edits ----

    [Fact]
    public async Task Refresh_WhileDirty_WhenTheUserDeclines_ReloadsNothingAndKeepsTheEdits()
    {
        await using var h = new Harness { PromptAnswer = false };
        var vm = await LoadedAsync(h);
        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1));
        h.GetMatrixCalls.ShouldBe(1);

        await vm.RefreshCommand.ExecuteAsync(null);

        h.GetMatrixCalls.ShouldBe(1, "declining must not fetch anything");
        vm.IsDirty.ShouldBeTrue();
        CellAt(vm, 0, 1).MachineId.ShouldBe(OfflineId);
        var prompt = h.Prompts.ShouldHaveSingleItem();
        prompt.Title.ShouldBe("変更を破棄");
        prompt.PrimaryText.ShouldBe("破棄して再読み込み");
        prompt.IsDestructive.ShouldBeTrue();
    }

    [Fact]
    public async Task Refresh_WhileDirty_WhenTheUserConfirms_ReloadsAndDropsTheEdits()
    {
        await using var h = new Harness { PromptAnswer = true };
        var vm = await LoadedAsync(h);
        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1));

        await vm.RefreshCommand.ExecuteAsync(null);

        h.GetMatrixCalls.ShouldBe(2);
        vm.IsDirty.ShouldBeFalse();
        CellAt(vm, 0, 1).IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public async Task Refresh_WhenNothingIsEdited_DoesNotAsk()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);

        await vm.RefreshCommand.ExecuteAsync(null);

        h.Prompts.ShouldBeEmpty();
        h.GetMatrixCalls.ShouldBe(2);
    }

    [Fact]
    public async Task AutoRefresh_WhileDirty_NeverTouchesTheServiceOrTheEdits()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);
        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1));
        h.Matrix = new MatrixSnapshot(2, 2, [new MatrixSlot(0, 0, SelfId, "MYPC", true)]);

        await vm.AutoRefreshAsync();

        h.GetMatrixCalls.ShouldBe(1);
        vm.IsDirty.ShouldBeTrue();
        CellAt(vm, 0, 1).MachineId.ShouldBe(OfflineId);
        CellAt(vm, 1, 0).MachineId.ShouldBe(LaptopId);
    }

    [Fact]
    public async Task AutoRefresh_WhenNothingIsEdited_PicksUpServerChanges()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);
        h.Matrix = new MatrixSnapshot(2, 2,
        [
            new MatrixSlot(0, 0, SelfId, "MYPC", true),
            new MatrixSlot(0, 1, LaptopId, "LAPTOP", false),
        ]);

        await vm.AutoRefreshAsync();

        h.GetMatrixCalls.ShouldBe(2);
        CellAt(vm, 1, 0).IsEmpty.ShouldBeTrue();
        CellAt(vm, 0, 1).MachineId.ShouldBe(LaptopId);
        vm.IsDirty.ShouldBeFalse();
    }

    [Fact]
    public async Task AutoRefresh_ResultThatArrivesAfterAnEdit_IsDropped()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);
        h.GetMatrixEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.GetMatrixGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Matrix = new MatrixSnapshot(2, 2, [new MatrixSlot(0, 0, SelfId, "MYPC", true)]);

        var auto = vm.AutoRefreshAsync();
        await h.GetMatrixEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        vm.AssignSelectedCommand.Execute(CellAt(vm, 0, 1)); // the user edits while the fetch is in flight
        h.GetMatrixGate.SetResult();
        await auto;

        vm.IsDirty.ShouldBeTrue();
        CellAt(vm, 0, 1).MachineId.ShouldBe(OfflineId);
        CellAt(vm, 1, 0).MachineId.ShouldBe(LaptopId, "the stale snapshot must not overwrite the edit");
    }

    // ---- service down ----

    [Fact]
    public async Task Load_ServiceDown_ShowsAnErrorState_NotALoneLoadingState()
    {
        await using var h = new Harness(serverRunning: false);
        var vm = new MatrixViewModel();

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.HasError.ShouldBeTrue();
        vm.ErrorMessage.ShouldBe(FriendlyError.ServiceUnavailable);
        vm.ErrorTitle.ShouldNotBeNullOrWhiteSpace();
        vm.IsLoadError.ShouldBeTrue("the error offers 再試行");
        vm.IsLoading.ShouldBeFalse();
        vm.HasLayout.ShouldBeFalse();
        vm.Cells.ShouldBeEmpty();
    }

    [Fact]
    public async Task Reload_WhenTheServiceIsGone_ClearsTheOldLayoutInsteadOfLeavingItLookingCurrent()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);
        vm.Cells.ShouldNotBeEmpty();

        await h.StopServiceAsync();
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.HasError.ShouldBeTrue();
        vm.ErrorMessage.ShouldBe(FriendlyError.ServiceUnavailable);
        vm.HasLayout.ShouldBeFalse();
        vm.Cells.ShouldBeEmpty();
        vm.Palette.ShouldBeEmpty();
        vm.IsLoading.ShouldBeFalse();
    }

    [Fact]
    public async Task Reload_RecoversWhenTheServiceComesBack_AndClearsTheError()
    {
        await using var h = new Harness();
        var vm = await LoadedAsync(h);
        await h.StopServiceAsync();
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.HasError.ShouldBeTrue();

        await using var back = new Harness();
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.HasError.ShouldBeFalse();
        vm.HasLayout.ShouldBeTrue();
        vm.Cells.Count.ShouldBe(4);
    }
}
