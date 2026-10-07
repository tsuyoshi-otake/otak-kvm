using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

/// <summary>
/// Machine Matrix editor. Loads the current layout from the Service,
/// lets the user reassign cells via drag-like click-to-assign (simple
/// first cut — full D&D can come later), and saves back.
/// </summary>
public sealed partial class MatrixViewModel : ObservableObject, IAutoRefreshable
{
    private bool _loadedOnce;

    public void StartAutoRefresh()
    {
        if (_loadedOnce)
        {
            return;
        }

        _loadedOnce = true;
        _ = RefreshAsync();
    }

    public void StopAutoRefresh() { }


    [ObservableProperty] private int _width = 4;
    [ObservableProperty] private int _height = 4;

    [ObservableProperty]
    private ObservableCollection<MatrixCellViewModel> _cells = [];

    [ObservableProperty]
    private ObservableCollection<MatrixPaletteItem> _palette = [];

    [ObservableProperty] private MatrixPaletteItem? _selectedPaletteItem;

    [ObservableProperty] private string _status = "マトリックスを取得してください。";

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var snapshot = await client.GetMatrixAsync();
            var state = await client.GetStateAsync();

            Width = snapshot.Width;
            Height = snapshot.Height;

            var palette = new ObservableCollection<MatrixPaletteItem>
            {
                new(0, "(empty)", false),
                new(state.SelfId, state.SelfName + " [self]", true),
            };
            foreach (var p in state.Peers)
            {
                palette.Add(new MatrixPaletteItem(p.Id, p.Name, false));
            }

            Palette = palette;
            SelectedPaletteItem = palette.Count > 0 ? palette[0] : null;

            var lookup = snapshot.Slots.ToDictionary(s => (s.X, s.Y));
            var cells = new ObservableCollection<MatrixCellViewModel>();
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var cell = new MatrixCellViewModel(x, y);
                    if (lookup.TryGetValue((x, y), out var slot))
                    {
                        cell.MachineId = slot.MachineId;
                        cell.DisplayName = slot.DisplayName;
                        cell.IsSelf = slot.IsSelf;
                    }

                    cells.Add(cell);
                }
            }

            Cells = cells;
            Status = $"取得完了: {Width}x{Height}, {snapshot.Slots.Count} 個のセルが埋まっています。";
        }
        catch (Exception ex)
        {
            Status = $"取得失敗: {ex.GetType().Name}: {ex.Message}";
        }
    }

    [RelayCommand]
    private void AssignSelected(MatrixCellViewModel? cell)
    {
        if (cell is null || SelectedPaletteItem is null)
        {
            return;
        }

        cell.MachineId = SelectedPaletteItem.MachineId;
        cell.DisplayName = SelectedPaletteItem.DisplayName;
        cell.IsSelf = SelectedPaletteItem.IsSelf;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        try
        {
            var slots = Cells
                .Where(c => c.MachineId != 0)
                .Select(c => new MatrixSlot(c.X, c.Y, c.MachineId, c.DisplayName, c.IsSelf))
                .ToArray();
            var snapshot = new MatrixSnapshot(Width, Height, slots);

            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            await client.SaveMatrixAsync(snapshot);
            Status = $"保存完了: {slots.Length} 個のセル。";
        }
        catch (Exception ex)
        {
            Status = $"保存失敗: {ex.GetType().Name}: {ex.Message}";
        }
    }
}

public sealed partial class MatrixCellViewModel : ObservableObject
{
    public int X { get; }
    public int Y { get; }

    [ObservableProperty] private uint _machineId;
    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty] private bool _isSelf;

    public MatrixCellViewModel(int x, int y)
    {
        X = x;
        Y = y;
    }
}

public sealed record MatrixPaletteItem(uint MachineId, string DisplayName, bool IsSelf);
