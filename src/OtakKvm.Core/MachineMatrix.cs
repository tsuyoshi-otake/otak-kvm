using System.Collections.Immutable;

namespace OtakKvm.Core;

/// <summary>
/// 2D arrangement of machines in screen-space. MWB supports at most four
/// machines on a 2x2 layout; otak-kvm native allows larger grids and reduces
/// to a 2x2 view when projecting for a legacy peer.
/// </summary>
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

        foreach (var ((x, y), _) in slots)
        {
            if (x < 0 || x >= width || y < 0 || y >= height)
            {
                throw new ArgumentException($"Slot ({x},{y}) is outside {width}x{height} matrix.", nameof(slots));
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
