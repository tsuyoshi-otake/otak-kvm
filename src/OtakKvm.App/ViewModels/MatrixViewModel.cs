using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

/// <summary>
/// 配置 (machine layout) editor. The user picks a PC from the palette, then
/// clicks the grid cell to put it in; saving sends the layout to the Service,
/// which uses it to decide where the cursor goes when it crosses a screen edge.
/// Edits live only in this ViewModel until saved, so every path that would
/// replace them (manual reload, auto refresh) checks <see cref="IsDirty"/> first.
/// A save sends the revision the edit started from; the Service keeps the
/// PCs it placed meanwhile, or refuses an edit from a layout it no longer
/// knows (#12).
/// </summary>
public sealed partial class MatrixViewModel : ObservableObject, IAutoRefreshable
{
    /// <summary>Grid size used when the Service reports an empty (0) dimension.</summary>
    internal const int FallbackWidth = 4;
    internal const int FallbackHeight = 1;

    /// <summary>Label of the palette entry that empties a cell. Never the default selection.</summary>
    public const string EmptyEntryName = "（マスを空にする）";

    /// <summary>Marker shown next to the PC this App belongs to.</summary>
    public const string SelfMarker = "（この PC）";

    private static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxAutoBackoff = TimeSpan.FromSeconds(60);

    private readonly PollingDriver _driver;

    // Layout as last loaded from / saved to the Service; IsDirty = cells differ from this.
    private HashSet<(int X, int Y, uint Id)> _baseline = [];
    private string _selfName = string.Empty;

    // Bumped by every edit, save and applied load. A load that started before a bump is stale.
    private int _version;

    // The Service's revision of the layout the edits started from (MatrixSnapshot.Revision).
    private long _revision;
    private bool _autoInFlight;
    private int _failureStreak;
    private DateTime _nextAutoAttemptUtc = DateTime.MinValue;

    [ObservableProperty] private int _width = FallbackWidth;
    [ObservableProperty] private int _height = FallbackHeight;

    [ObservableProperty]
    private ObservableCollection<MatrixCellViewModel> _cells = [];

    [ObservableProperty]
    private ObservableCollection<MatrixPaletteItem> _palette = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedLabel))]
    private MatrixPaletteItem? _selectedPaletteItem;

    /// <summary>True once a layout from the Service is on screen; false while loading or after a failed load.</summary>
    [ObservableProperty] private bool _hasLayout;

    /// <summary>True while the first layout (or the one after a failure) is being fetched.</summary>
    [ObservableProperty] private bool _isLoading;

    /// <summary>A user-started reload or save is running; edits and further commands are ignored meanwhile.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private bool _isBusy;

    /// <summary>The cells differ from what the Service has ("未保存の変更があります").</summary>
    [ObservableProperty] private bool _isDirty;

    [ObservableProperty] private bool _hasError;

    /// <summary>The error came from loading (so 再試行 makes sense); false for a failed save.</summary>
    [ObservableProperty] private bool _isLoadError;

    [ObservableProperty] private string _errorTitle = string.Empty;
    [ObservableProperty] private string _errorMessage = string.Empty;

    /// <summary>Why the current layout cannot be saved; empty when it can.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasValidationMessage))]
    private string _validationMessage = string.Empty;

    [ObservableProperty] private string _saveResultMessage = string.Empty;
    [ObservableProperty] private bool _hasSaveResult;

    public MatrixViewModel()
    {
        _driver = new PollingDriver(AutoRefreshInterval, AutoRefreshAsync);
    }

    public bool HasValidationMessage => !string.IsNullOrEmpty(ValidationMessage);

    public string SelectedLabel => $"選択中: {SelectedPaletteItem?.Caption ?? "なし"}";

    public void StartAutoRefresh()
    {
        // Showing the page is an explicit look at the data: skip any failure back-off.
        _nextAutoAttemptUtc = DateTime.MinValue;
        _driver.Start();
    }

    public void StopAutoRefresh() => _driver.Stop();

    /// <summary>
    /// One polling tick. Never touches unsaved edits: it does nothing while
    /// dirty or while a user action runs, and drops a result that arrives
    /// after an edit. While the Service keeps failing the attempts back off.
    /// </summary>
    internal async Task AutoRefreshAsync()
    {
        if (IsBusy || IsDirty || _autoInFlight || DateTime.UtcNow < _nextAutoAttemptUtc)
        {
            return;
        }

        _autoInFlight = true;
        try
        {
            await LoadAsync(auto: true);
        }
        finally
        {
            _autoInFlight = false;
        }
    }

    private bool CanOperate() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (IsDirty && !await UserPrompt.ConfirmAsync(
                "変更を破棄",
                "保存していない配置の変更を破棄して、サービスから読み込み直します。",
                "破棄して再読み込み",
                isDestructive: true))
        {
            return;
        }

        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        HasSaveResult = false;
        try
        {
            await LoadAsync(auto: false);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void AssignSelected(MatrixCellViewModel? cell)
    {
        if (cell is null || SelectedPaletteItem is not { } item || IsBusy || !HasLayout)
        {
            return;
        }

        if (item.IsEmptyEntry)
        {
            if (cell.IsEmpty)
            {
                return;
            }

            cell.Clear();
        }
        else
        {
            if (cell.MachineId == item.MachineId)
            {
                return;
            }

            // A PC appears at most once: placing it elsewhere moves it.
            foreach (var other in Cells.Where(c => c.MachineId == item.MachineId))
            {
                other.Clear();
            }

            cell.Set(item.MachineId, item.Name, item.IsSelf);
        }

        OnLayoutEdited();
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task SaveAsync()
    {
        if (IsBusy || !HasLayout)
        {
            return;
        }

        ValidationMessage = Validate() ?? string.Empty;
        if (HasValidationMessage)
        {
            return;
        }

        IsBusy = true;
        HasSaveResult = false;
        ClearError();
        try
        {
            var slots = Cells
                .Where(c => c.MachineId != 0)
                .Select(c => new MatrixSlot(c.X, c.Y, c.MachineId, c.DisplayName, c.IsSelf))
                .ToArray();

            MatrixSaveResult result;
            await using (var client = await ServiceConnection.ConnectAsync())
            {
                result = await client.SaveMatrixAsync(new MatrixSnapshot(Width, Height, slots, _revision));
            }

            switch (result.ParsedOutcome)
            {
                case MatrixSaveOutcome.Saved:
                    MarkSaved(slots);
                    _revision = result.Revision;
                    SaveResultMessage = $"保存しました（{slots.Length} 台を配置）。";
                    HasSaveResult = true;
                    break;
                case MatrixSaveOutcome.Merged:
                    // Stored with PCs this screen does not show yet: load what was stored.
                    MarkSaved(slots);
                    SaveResultMessage = "保存しました。編集中に接続した PC も配置に残しています。";
                    HasSaveResult = true;
                    await LoadAsync(auto: false);
                    break;
                case MatrixSaveOutcome.Stale:
                    await LoadAsync(auto: false);
                    if (!HasError)
                    {
                        ShowError(
                            "保存できませんでした",
                            "編集を始めた後に配置が変わりました。最新の配置を読み込み直したので、もう一度置いて保存してください。",
                            isLoadError: false);
                    }

                    break;
                case MatrixSaveOutcome.Invalid:
                    ShowError(
                        "保存できませんでした",
                        $"サービスがこの配置を受け付けませんでした（{result.Detail}）。配置を直してから保存してください。",
                        isLoadError: false);
                    break;
                case MatrixSaveOutcome.WriteFailed:
                    ShowError(
                        "保存に失敗しました",
                        "サービスが配置ファイルに書き込めませんでした。配置は変わっていません。もう一度保存してください。",
                        isLoadError: false);
                    break;
                default:
                    ShowError(
                        "保存に失敗しました",
                        $"サービスから分からない結果（{result.Outcome}）が返りました。再読み込みして配置を確かめてください。",
                        isLoadError: false);
                    break;
            }
        }
        catch (Exception ex)
        {
            ShowError("保存に失敗しました", FriendlyError.Describe(ex), isLoadError: false);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void MarkSaved(IEnumerable<MatrixSlot> slots)
    {
        _baseline = slots.Select(s => (s.X, s.Y, s.MachineId)).ToHashSet();
        _version++;
        IsDirty = false;
    }

    private async Task LoadAsync(bool auto)
    {
        var startVersion = _version;
        if (!HasLayout)
        {
            IsLoading = true;
        }

        try
        {
            var data = await FetchAsync();
            if (auto && _version != startVersion)
            {
                return; // edited or saved while we were fetching: the result is stale
            }

            Apply(data);
            _failureStreak = 0;
            _nextAutoAttemptUtc = DateTime.MinValue;
            ClearError();
        }
        catch (Exception ex)
        {
            if (auto && _version != startVersion)
            {
                return;
            }

            RegisterLoadFailure();
            ShowError("配置を読み込めません", FriendlyError.Describe(ex), isLoadError: true);
            if (!IsDirty)
            {
                ClearLayout(); // never leave old data on screen looking current
            }
        }
        finally
        {
            IsLoading = false;
        }
    }

    private static async Task<LoadedLayout> FetchAsync()
    {
        await using var client = await ServiceConnection.ConnectAsync();
        var matrix = await client.GetMatrixAsync();
        var state = await client.GetStateAsync();
        var paired = await client.ListPairedPeersAsync();
        return new LoadedLayout(matrix, state, paired);
    }

    private void Apply(LoadedLayout data)
    {
        var (matrix, state, paired) = data;
        _selfName = state.SelfName;

        var items = BuildPalette(state, paired);
        var knownNames = items
            .Where(i => !i.IsEmptyEntry)
            .ToDictionary(i => i.MachineId, i => i.Name);

        var slots = new Dictionary<(int X, int Y), MatrixSlot>();
        foreach (var slot in matrix.Slots)
        {
            if (slot.MachineId != 0 && slot.X >= 0 && slot.Y >= 0)
            {
                slots[(slot.X, slot.Y)] = slot;
            }
        }

        // Never hide a placed PC: the grid is at least as large as the furthest slot.
        var width = Math.Max(
            matrix.Width > 0 ? matrix.Width : FallbackWidth,
            slots.Count == 0 ? 0 : slots.Keys.Max(k => k.X) + 1);
        var height = Math.Max(
            matrix.Height > 0 ? matrix.Height : FallbackHeight,
            slots.Count == 0 ? 0 : slots.Keys.Max(k => k.Y) + 1);

        var cells = new List<MatrixCellViewModel>(width * height);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var cell = new MatrixCellViewModel(x, y);
                if (slots.TryGetValue((x, y), out var slot))
                {
                    var name = !string.IsNullOrWhiteSpace(slot.DisplayName)
                        ? slot.DisplayName
                        : knownNames.GetValueOrDefault(slot.MachineId) ?? MatrixPaletteItem.HexName(slot.MachineId);
                    cell.Set(slot.MachineId, name, slot.IsSelf || slot.MachineId == state.SelfId);
                }

                cells.Add(cell);
            }
        }

        // Replace the collections only when something changed, so a quiet
        // auto refresh does not rebuild the buttons under the user's keyboard focus.
        var cellsChanged = IsDirty || !SameCells(Cells, cells);
        if (cellsChanged)
        {
            Width = width;
            Height = height;
            Cells = new ObservableCollection<MatrixCellViewModel>(cells);
        }

        _baseline = slots.Values.Select(s => (s.X, s.Y, s.MachineId)).ToHashSet();

        var previousSelection = SelectedPaletteItem;
        var paletteChanged = !SamePalette(Palette, items);
        if (paletteChanged)
        {
            Palette = new ObservableCollection<MatrixPaletteItem>(items);
        }

        if (paletteChanged || SelectedPaletteItem is null)
        {
            SelectedPaletteItem =
                (previousSelection is null
                    ? null
                    : Palette.FirstOrDefault(i => i.MachineId == previousSelection.MachineId))
                ?? DefaultSelection();
        }

        HasLayout = true;
        IsDirty = false;
        _revision = matrix.Revision;
        _version++;
        UpdatePlacementMarks();
        ValidationMessage = Validate() ?? string.Empty;
    }

    private static List<MatrixPaletteItem> BuildPalette(
        ServiceStatusSnapshot state, IReadOnlyList<PairedPeerSnapshot> paired)
    {
        var items = new List<MatrixPaletteItem>();
        var seen = new HashSet<uint>();

        if (state.SelfId != 0 && seen.Add(state.SelfId))
        {
            items.Add(MatrixPaletteItem.ForSelf(state.SelfId, state.SelfName));
        }

        foreach (var peer in state.Peers)
        {
            if (peer.Id != 0 && seen.Add(peer.Id))
            {
                items.Add(MatrixPaletteItem.ForPeer(peer.Id, peer.Name, peer.State));
            }
        }

        foreach (var peer in paired)
        {
            if (peer.Id != 0 && seen.Add(peer.Id))
            {
                items.Add(MatrixPaletteItem.ForOfflinePeer(peer.Id, peer.Name));
            }
        }

        items.Add(MatrixPaletteItem.CreateEmptyEntry());
        return items;
    }

    /// <summary>First PC that is not placed yet, else the first PC; never the empty entry.</summary>
    private MatrixPaletteItem? DefaultSelection()
    {
        var placed = Cells.Where(c => c.MachineId != 0).Select(c => c.MachineId).ToHashSet();
        var pcs = Palette.Where(i => !i.IsEmptyEntry).ToArray();
        return pcs.FirstOrDefault(i => !placed.Contains(i.MachineId)) ?? pcs.FirstOrDefault();
    }

    private static bool SameCells(
        IReadOnlyList<MatrixCellViewModel> current, IReadOnlyList<MatrixCellViewModel> loaded) =>
        current.Count == loaded.Count
        && current.Zip(loaded).All(p =>
            p.First.X == p.Second.X && p.First.Y == p.Second.Y
            && p.First.MachineId == p.Second.MachineId
            && p.First.DisplayName == p.Second.DisplayName
            && p.First.IsSelf == p.Second.IsSelf);

    private static bool SamePalette(
        IReadOnlyList<MatrixPaletteItem> current, IReadOnlyList<MatrixPaletteItem> loaded) =>
        current.Count == loaded.Count
        && current.Zip(loaded).All(p =>
            p.First.MachineId == p.Second.MachineId
            && p.First.Name == p.Second.Name
            && p.First.Hint == p.Second.Hint
            && p.First.IsSelf == p.Second.IsSelf
            && p.First.IsEmptyEntry == p.Second.IsEmptyEntry);

    private void OnLayoutEdited()
    {
        _version++;
        HasSaveResult = false;
        if (HasError && !IsLoadError)
        {
            ClearError(); // a failed save no longer describes what is on screen
        }

        UpdatePlacementMarks();
        var current = Cells
            .Where(c => c.MachineId != 0)
            .Select(c => (c.X, c.Y, c.MachineId))
            .ToHashSet();
        IsDirty = !current.SetEquals(_baseline);
        ValidationMessage = Validate() ?? string.Empty;
    }

    private void UpdatePlacementMarks()
    {
        var placed = Cells.Where(c => c.MachineId != 0).Select(c => c.MachineId).ToHashSet();
        foreach (var item in Palette)
        {
            item.IsPlaced = !item.IsEmptyEntry && placed.Contains(item.MachineId);
        }
    }

    /// <summary>
    /// Null when the layout may be saved. This PC must be placed exactly once
    /// and no PC may occupy two cells; both would make the Service route the
    /// cursor to a wrong or missing neighbour.
    /// </summary>
    internal string? Validate()
    {
        if (!HasLayout)
        {
            return null;
        }

        var placed = Cells.Where(c => c.MachineId != 0).ToArray();
        var doubled = placed
            .GroupBy(c => c.MachineId)
            .Where(g => g.Count() > 1)
            .Select(g => g.First().DisplayName)
            .ToList();
        if (placed.Count(c => c.IsSelf) > 1 && !doubled.Contains(_selfName))
        {
            doubled.Add(_selfName);
        }

        if (doubled.Count > 0)
        {
            return $"同じ PC が複数のマスに置かれています（{string.Join("、", doubled)}）。"
                + "1 台の PC は 1 つのマスにだけ置いてください。";
        }

        if (!placed.Any(c => c.IsSelf))
        {
            var who = string.IsNullOrWhiteSpace(_selfName) ? "この PC" : $"この PC（{_selfName}）";
            return $"{who}がどのマスにも置かれていません。パレットから選んで、いずれかのマスに置いてください。";
        }

        return null;
    }

    private void RegisterLoadFailure()
    {
        _failureStreak = Math.Min(_failureStreak + 1, 10);
        var seconds = Math.Min(
            MaxAutoBackoff.TotalSeconds,
            AutoRefreshInterval.TotalSeconds * Math.Pow(2, _failureStreak - 1));
        var jitter = 0.75 + (Random.Shared.NextDouble() * 0.5);
        _nextAutoAttemptUtc = DateTime.UtcNow.AddSeconds(seconds * jitter);
    }

    private void ShowError(string title, string message, bool isLoadError)
    {
        ErrorTitle = title;
        ErrorMessage = message;
        IsLoadError = isLoadError;
        HasError = true;
    }

    private void ClearError()
    {
        HasError = false;
        IsLoadError = false;
        ErrorTitle = string.Empty;
        ErrorMessage = string.Empty;
    }

    private void ClearLayout()
    {
        Cells = [];
        Palette = [];
        SelectedPaletteItem = null;
        _baseline = [];
        HasLayout = false;
        IsDirty = false;
        ValidationMessage = string.Empty;
    }

    private sealed record LoadedLayout(
        MatrixSnapshot Matrix,
        ServiceStatusSnapshot State,
        IReadOnlyList<PairedPeerSnapshot> Paired);
}

/// <summary>One grid cell: empty (<see cref="MachineId"/> 0) or holding a PC.</summary>
public sealed partial class MatrixCellViewModel : ObservableObject
{
    public int X { get; }
    public int Y { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(IsOccupied))]
    [NotifyPropertyChangedFor(nameof(ToolTipText))]
    private uint _machineId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTipText))]
    private string _displayName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTipText))]
    private bool _isSelf;

    public MatrixCellViewModel(int x, int y)
    {
        X = x;
        Y = y;
    }

    public bool IsEmpty => MachineId == 0;

    public bool IsOccupied => MachineId != 0;

    /// <summary>Full text for the hover tip and screen readers; the cell itself may trim a long name.</summary>
    public string ToolTipText => IsEmpty
        ? "空きマス"
        : IsSelf ? DisplayName + MatrixViewModel.SelfMarker : DisplayName;

    internal void Set(uint machineId, string displayName, bool isSelf)
    {
        MachineId = machineId;
        DisplayName = displayName;
        IsSelf = isSelf;
    }

    internal void Clear() => Set(0, string.Empty, false);
}

/// <summary>
/// One choice in the palette: a PC (this one, connected, or paired but
/// offline) or the explicit "empty the cell" entry.
/// </summary>
public sealed partial class MatrixPaletteItem : ObservableObject
{
    private MatrixPaletteItem(
        uint machineId, string name, bool isSelf, bool isEmptyEntry, string hint, StatusSeverity severity)
    {
        MachineId = machineId;
        Name = name;
        IsSelf = isSelf;
        IsEmptyEntry = isEmptyEntry;
        Hint = hint;
        Severity = severity;
    }

    public uint MachineId { get; }
    public string Name { get; }
    public bool IsSelf { get; }
    public bool IsEmptyEntry { get; }

    /// <summary>Connection hint: この PC / 接続済み / 未接続 ...</summary>
    public string Hint { get; }

    public StatusSeverity Severity { get; }

    public SolidColorBrush HintBrush => PeerStatePresentation.BrushFor(Severity);

    /// <summary>Name as shown in "選択中: ..." and in tips; marks this PC.</summary>
    public string Caption => IsSelf ? Name + MatrixViewModel.SelfMarker : Name;

    /// <summary>Hint plus "配置済み" once the PC sits in a cell.</summary>
    public string StatusLine => IsPlaced && Hint.Length > 0 ? $"{Hint}・配置済み"
        : IsPlaced ? "配置済み"
        : Hint;

    public string ToolTipText => IsEmptyEntry ? Name : $"{Caption}（{StatusLine}）";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusLine))]
    [NotifyPropertyChangedFor(nameof(ToolTipText))]
    private bool _isPlaced;

    internal static string HexName(uint machineId) => $"0x{machineId:X8}";

    private static string NameOrHex(uint machineId, string? name) =>
        string.IsNullOrWhiteSpace(name) ? HexName(machineId) : name;

    internal static MatrixPaletteItem ForSelf(uint machineId, string? name) =>
        new(machineId, NameOrHex(machineId, name), true, false, "この PC", StatusSeverity.Neutral);

    internal static MatrixPaletteItem ForPeer(uint machineId, string? name, string? state)
    {
        var (label, severity) = PeerStatePresentation.Describe(state);
        return new(machineId, NameOrHex(machineId, name), false, false, label, severity);
    }

    /// <summary>A paired PC the Service has no live session with.</summary>
    internal static MatrixPaletteItem ForOfflinePeer(uint machineId, string? name) =>
        new(machineId, NameOrHex(machineId, name), false, false, "未接続", StatusSeverity.Neutral);

    internal static MatrixPaletteItem CreateEmptyEntry() =>
        new(0, MatrixViewModel.EmptyEntryName, false, true, "クリックしたマスを空にします", StatusSeverity.Neutral);
}
