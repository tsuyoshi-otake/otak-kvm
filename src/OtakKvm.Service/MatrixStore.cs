using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service;

/// <summary>
/// File-backed machine matrix. Persisted as JSON at
/// <c>%ProgramData%\otak-kvm\matrix.json</c>. Updated in-place when the
/// user edits the layout from the App; the Service reads it on
/// construction and whenever the UI triggers a save (hot-reload).
/// </summary>
/// <remarks>
/// Each slot also remembers the display name of the machine that last
/// occupied it. MWB peers present a different MachineId on every
/// handshake, so <see cref="EnsurePeer"/> keys auto-placement on that name;
/// keying on the id alone fills the matrix with unreachable ghosts.
/// </remarks>
public sealed class MatrixStore
{
    public string FilePath { get; }

    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private MachineMatrix _current;
    private ImmutableDictionary<MachineId, string> _names = ImmutableDictionary<MachineId, string>.Empty;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    public MatrixStore(string? pathOverride = null, ILogger<MatrixStore>? logger = null)
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "otak-kvm");
        Directory.CreateDirectory(root);
        _logger = logger;
        FilePath = pathOverride ?? Path.Combine(root, "matrix.json");
        _current = Load(out var names) ?? MachineMatrix.Empty(4, 4);
        _names = names;
    }

    public MachineMatrix Current
    {
        get { lock (_gate) { return _current; } }
    }

    /// <summary>Last known display name of a machine placed in the matrix.</summary>
    public string? NameOf(MachineId id)
    {
        lock (_gate)
        {
            return _names.TryGetValue(id, out var name) ? name : null;
        }
    }

    /// <summary>
    /// Replace the layout (user edit from the App). Names are kept for the
    /// machines that remain in the new layout.
    /// </summary>
    public void Save(MachineMatrix matrix)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        lock (_gate)
        {
            var present = matrix.Slots.Values.ToHashSet();
            Commit(matrix, _names.Where(kvp => present.Contains(kvp.Key)).ToImmutableDictionary());
        }
    }

    /// <summary>
    /// Make sure a freshly connected peer has a slot, so edge crossing works
    /// without the user opening the layout editor. Rules, first match wins:
    /// <list type="number">
    /// <item>self or <see cref="MachineId.None"/> → <see cref="PeerPlacementKind.Ignored"/>;</item>
    /// <item>self is anchored at (0,0) when it has no slot yet;</item>
    /// <item>the id already has a slot → left where it is (name refreshed);</item>
    /// <item>a slot remembered under the same display name (case-insensitive)
    ///       → the new id takes that slot in place;</item>
    /// <item>the first slot in reading order that is empty, or holds a
    ///       nameless id that is not connected (a ghost from before names
    ///       were stored);</item>
    /// <item>otherwise <see cref="PeerPlacementKind.NoRoom"/>.</item>
    /// </list>
    /// Named machines that are offline keep their slot: the user placed them.
    /// </summary>
    /// <param name="isConnected">Whether an id currently has a live session.</param>
    public PeerPlacement EnsurePeer(
        MachineId selfId, MachineId peerId, string? peerName, Func<MachineId, bool> isConnected)
    {
        ArgumentNullException.ThrowIfNull(isConnected);
        if (peerId == MachineId.None || peerId == selfId)
        {
            return new PeerPlacement(PeerPlacementKind.Ignored);
        }

        var name = string.IsNullOrWhiteSpace(peerName) ? null : peerName;
        lock (_gate)
        {
            var matrix = _current;
            var names = _names;
            if (selfId != MachineId.None && !matrix.Slots.Values.Contains(selfId))
            {
                matrix = matrix.WithSlot(0, 0, selfId);
            }

            if (TryFindSlot(matrix, peerId, out var existing))
            {
                if (name is not null && (!names.TryGetValue(peerId, out var known) || known != name))
                {
                    names = names.SetItem(peerId, name);
                }

                CommitIfChanged(matrix, names);
                return new PeerPlacement(PeerPlacementKind.AlreadyPresent, existing.X, existing.Y);
            }

            if (name is not null)
            {
                foreach (var ((x, y), id) in matrix.Slots)
                {
                    if (id != selfId
                        && names.TryGetValue(id, out var slotName)
                        && string.Equals(slotName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        Commit(matrix.WithSlot(x, y, peerId), names.Remove(id).SetItem(peerId, name));
                        return new PeerPlacement(PeerPlacementKind.ReplacedSameName, x, y, id);
                    }
                }
            }

            for (var y = 0; y < matrix.Height; y++)
            {
                for (var x = 0; x < matrix.Width; x++)
                {
                    var occupant = matrix.At(x, y);
                    var empty = occupant == MachineId.None;
                    var ghost = !empty
                        && occupant != selfId
                        && !names.ContainsKey(occupant)
                        && !isConnected(occupant);
                    if (!empty && !ghost)
                    {
                        continue;
                    }

                    if (name is not null)
                    {
                        names = names.SetItem(peerId, name);
                    }

                    Commit(matrix.WithSlot(x, y, peerId), names);
                    return empty
                        ? new PeerPlacement(PeerPlacementKind.PlacedEmpty, x, y)
                        : new PeerPlacement(PeerPlacementKind.ReplacedStale, x, y, occupant);
                }
            }

            CommitIfChanged(matrix, names);
            return new PeerPlacement(PeerPlacementKind.NoRoom);
        }
    }

    private static bool TryFindSlot(MachineMatrix matrix, MachineId id, out (int X, int Y) slot)
    {
        foreach (var (key, value) in matrix.Slots)
        {
            if (value == id)
            {
                slot = key;
                return true;
            }
        }

        slot = default;
        return false;
    }

    private void CommitIfChanged(MachineMatrix matrix, ImmutableDictionary<MachineId, string> names)
    {
        if (!ReferenceEquals(matrix, _current) || !ReferenceEquals(names, _names))
        {
            Commit(matrix, names);
        }
    }

    // Caller holds _gate. Writing under the lock keeps the file in step with
    // _current when a UI save and a peer connect race.
    private void Commit(MachineMatrix matrix, ImmutableDictionary<MachineId, string> names)
    {
        _current = matrix;
        _names = names;
        var dto = new MatrixDto(
            matrix.Width,
            matrix.Height,
            [.. matrix.Slots.Select(kvp => new SlotDto(
                kvp.Key.X,
                kvp.Key.Y,
                kvp.Value.Value,
                names.TryGetValue(kvp.Value, out var name) ? name : null))]);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(dto, SerializerOptions));
    }

    private MachineMatrix? Load(out ImmutableDictionary<MachineId, string> names)
    {
        names = ImmutableDictionary<MachineId, string>.Empty;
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
            var nameBuilder = ImmutableDictionary.CreateBuilder<MachineId, string>();
            foreach (var s in dto.Slots)
            {
                var id = new MachineId(s.MachineId);
                builder[(s.X, s.Y)] = id;
                if (!string.IsNullOrWhiteSpace(s.Name))
                {
                    nameBuilder[id] = s.Name;
                }
            }

            var matrix = new MachineMatrix(dto.Width, dto.Height, builder.ToImmutable());
            names = nameBuilder.ToImmutable();
            return matrix;
        }
        catch (Exception ex)
        {
            // An unreadable file means an empty layout until the next save
            // overwrites it; say so instead of failing silently.
            _logger?.LogWarning(
                KvmLogEvents.MatrixFailed,
                ex,
                "Matrix file {Path} could not be read; starting with an empty layout",
                FilePath);
            return null;
        }
    }

    private sealed record MatrixDto(int Width, int Height, IReadOnlyList<SlotDto> Slots);

    // Name is optional so matrix.json files written before names were
    // persisted still load.
    private sealed record SlotDto(int X, int Y, uint MachineId, string? Name = null);
}

/// <summary>Outcome of <see cref="MatrixStore.EnsurePeer"/>.</summary>
public enum PeerPlacementKind
{
    /// <summary>Self or <see cref="MachineId.None"/>; nothing to place.</summary>
    Ignored,

    /// <summary>The id already had a slot; it was left in place.</summary>
    AlreadyPresent,

    /// <summary>A reconnect under a new id took over the slot remembered for its name.</summary>
    ReplacedSameName,

    /// <summary>Placed in the first empty slot.</summary>
    PlacedEmpty,

    /// <summary>Took over a slot held by a nameless, disconnected id.</summary>
    ReplacedStale,

    /// <summary>Every slot holds self, a connected peer, or a named machine.</summary>
    NoRoom,
}

/// <param name="Kind">Which rule placed the peer.</param>
/// <param name="X">Slot column, or -1 when not placed.</param>
/// <param name="Y">Slot row, or -1 when not placed.</param>
/// <param name="Replaced">Previous occupant of the slot, or <see cref="MachineId.None"/>.</param>
public readonly record struct PeerPlacement(
    PeerPlacementKind Kind, int X = -1, int Y = -1, MachineId Replaced = default);
