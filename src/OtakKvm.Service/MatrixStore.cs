using System.Collections.Immutable;
using System.Text.Json;
using OtakKvm.Core;

namespace OtakKvm.Service;

/// <summary>
/// File-backed machine matrix. Persisted as JSON at
/// <c>%ProgramData%\otak-kvm\matrix.json</c>. Updated in-place when the
/// user edits the layout from the App; the Service reads it on
/// construction and whenever the UI triggers a save (hot-reload).
/// </summary>
public sealed class MatrixStore
{
    public string FilePath { get; }

    private readonly object _gate = new();
    private MachineMatrix _current;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    public MatrixStore(string? pathOverride = null)
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "otak-kvm");
        Directory.CreateDirectory(root);
        FilePath = pathOverride ?? Path.Combine(root, "matrix.json");
        _current = Load() ?? MachineMatrix.Empty(4, 4);
    }

    public MachineMatrix Current
    {
        get { lock (_gate) { return _current; } }
    }

    public void Save(MachineMatrix matrix)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        lock (_gate)
        {
            _current = matrix;
        }

        var dto = new MatrixDto(
            matrix.Width,
            matrix.Height,
            [.. matrix.Slots.Select(kvp =>
                new SlotDto(kvp.Key.X, kvp.Key.Y, kvp.Value.Value))]);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(dto, SerializerOptions));
    }

    private MachineMatrix? Load()
    {
        if (!File.Exists(FilePath))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(FilePath);
            var dto = JsonSerializer.Deserialize<MatrixDto>(stream, SerializerOptions);
            if (dto is null)
            {
                return null;
            }

            var builder = ImmutableDictionary.CreateBuilder<(int, int), MachineId>();
            foreach (var s in dto.Slots)
            {
                builder[(s.X, s.Y)] = new MachineId(s.MachineId);
            }

            return new MachineMatrix(dto.Width, dto.Height, builder.ToImmutable());
        }
        catch
        {
            return null;
        }
    }

    private sealed record MatrixDto(int Width, int Height, IReadOnlyList<SlotDto> Slots);
    private sealed record SlotDto(int X, int Y, uint MachineId);
}
