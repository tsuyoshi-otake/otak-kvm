using System.Collections.Immutable;

namespace OtakKvm.Core;

/// <summary>
/// 2D arrangement of machines in screen-space. MWB supports at most four
/// machines on a 2x2 layout; otak-kvm native allows larger grids and reduces
/// to a 2x2 view when projecting for a legacy peer.
/// </summary>
/// <remarks>
/// A machine holds at most one slot: with the same id in two slots its
/// neighbours would depend on dictionary order (#12).
/// </remarks>
public sealed record MachineMatrix
{
    public int Width { get; }

    public int Height { get; }

    public ImmutableDictionary<(int X, int Y), MachineId> Slots { get; }

    public MachineMatrix(int width, int height, ImmutableDictionary<(int, int), MachineId> slots)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        ArgumentNullException.ThrowIfNull(slots);

        var placed = new HashSet<MachineId>();
        foreach (var ((x, y), id) in slots)
        {
            if (x < 0 || x >= width || y < 0 || y >= height)
            {
                throw new ArgumentException($"Slot ({x},{y}) is outside {width}x{height} matrix.", nameof(slots));
            }

            if (id != MachineId.None && !placed.Add(id))
            {
                throw new ArgumentException($"Machine {id} is in more than one slot.", nameof(slots));
            }
        }

        Width = width;
        Height = height;
        Slots = slots;
    }

    public static MachineMatrix Empty(int width, int height) =>
        new(width, height, ImmutableDictionary<(int, int), MachineId>.Empty);

    public MachineId At(int x, int y) => Slots.TryGetValue((x, y), out var id) ? id : MachineId.None;

    public MachineMatrix WithSlot(int x, int y, MachineId id) =>
        new(Width, Height, Slots.SetItem((x, y), id));

    public MachineMatrix WithoutSlot(int x, int y) =>
        new(Width, Height, Slots.Remove((x, y)));

    /// <summary>
    /// Produce a 2x2 projection for an MWB peer. The peer itself goes in the
    /// slot closest to its native position; other machines collapse into the
    /// remaining three slots by proximity. Empty matrix is returned if the
    /// peer is not in this matrix.
    /// </summary>
    public MachineMatrix ProjectForLegacy(MachineId legacyPeer)
    {
        if (legacyPeer == MachineId.None)
        {
            throw new ArgumentException("Legacy peer id cannot be None.", nameof(legacyPeer));
        }

        var origin = FindSlot(legacyPeer);
        if (origin is null)
        {
            return Empty(2, 2);
        }

        var anchor = origin.Value;
        var builder = ImmutableDictionary.CreateBuilder<(int, int), MachineId>();
        builder[(0, 0)] = legacyPeer;

        var remaining = Slots
            .Where(kvp => kvp.Value != legacyPeer)
            .OrderBy(kvp =>
                Math.Abs(kvp.Key.X - anchor.X) + Math.Abs(kvp.Key.Y - anchor.Y))
            .Take(3)
            .ToArray();

        (int X, int Y)[] slots = [(1, 0), (0, 1), (1, 1)];
        for (var i = 0; i < remaining.Length; i++)
        {
            builder[slots[i]] = remaining[i].Value;
        }

        return new MachineMatrix(2, 2, builder.ToImmutable());
    }

    /// <summary>Direction of an edge transition.</summary>
    public enum Direction
    {
        Left,
        Right,
        Up,
        Down,
    }

    /// <summary>
    /// Return the machine that sits adjacent to <paramref name="from"/> in
    /// <paramref name="direction"/>, or <see cref="MachineId.None"/> if the
    /// source isn't in the matrix, no neighbour exists, or the neighbour
    /// cell is empty. Edge-of-matrix means "no neighbour" — callers decide
    /// whether wrap-around is desired.
    /// </summary>
    public MachineId GetNeighbour(MachineId from, Direction direction)
    {
        var slot = FindSlot(from);
        if (slot is null)
        {
            return MachineId.None;
        }

        var (x, y) = slot.Value;
        (int nx, int ny) = direction switch
        {
            Direction.Left => (x - 1, y),
            Direction.Right => (x + 1, y),
            Direction.Up => (x, y - 1),
            Direction.Down => (x, y + 1),
            _ => (-1, -1),
        };

        if (nx < 0 || nx >= Width || ny < 0 || ny >= Height)
        {
            return MachineId.None;
        }

        return At(nx, ny);
    }

    /// <summary>Index-based lookup. F1..F4 → slot 0..3 in reading order.</summary>
    public MachineId GetByIndex(int index)
    {
        if (index < 0)
        {
            return MachineId.None;
        }

        var ordered = Slots
            .OrderBy(kvp => kvp.Key.Y)
            .ThenBy(kvp => kvp.Key.X)
            .ToArray();
        if (index >= ordered.Length)
        {
            return MachineId.None;
        }

        return ordered[index].Value;
    }

    private (int X, int Y)? FindSlot(MachineId id)
    {
        foreach (var ((x, y), value) in Slots)
        {
            if (value == id)
            {
                return (x, y);
            }
        }

        return null;
    }
}
