using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Ipc;

namespace OtakKvm.Service;

/// <summary>
/// File-backed machine matrix. Persisted as JSON at
/// <c>%ProgramData%\otak-kvm\matrix.json</c> through <see cref="MatrixFile"/>.
/// Updated when the user saves the layout from the App and when a peer
/// connects (<see cref="EnsurePeer"/>).
/// </summary>
/// <remarks>
/// <para>Each slot also remembers the display name of the machine that last
/// occupied it. MWB peers present a different MachineId on every
/// handshake, so <see cref="EnsurePeer"/> keys auto-placement on that name;
/// keying on the id alone fills the matrix with unreachable ghosts.</para>
/// <para>Every change gets a new <see cref="MatrixRevision.Revision"/>. The
/// App sends back the revision its edit started from, and a save from an
/// older revision keeps the peers placed in between (<see cref="Save"/>,
/// #12).</para>
/// </remarks>
public sealed class MatrixStore
{
    /// <summary>How many earlier layouts a save from an older revision can still be merged against.</summary>
    internal const int HistoryDepth = 32;

    private readonly MatrixFile _file;
    private readonly object _gate = new();

    // Layouts by revision, oldest first; the last one is _current.
    private readonly Queue<MatrixRevision> _history = new();
    private MachineMatrix _current;
    private ImmutableDictionary<MachineId, string> _names;
    private long _revision;

    // The last write failed, so the file is behind _current.
    private bool _unsaved;

    public MatrixStore(string? pathOverride = null, ILogger<MatrixStore>? logger = null)
        : this(pathOverride, logger, TimeProvider.System, openTemp: null)
    {
    }

    /// <param name="openTemp">See <see cref="MatrixFile"/>; tests make writes fail with it.</param>
    internal MatrixStore(string? pathOverride, ILogger? logger, TimeProvider time, Func<string, Stream>? openTemp)
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "otak-kvm");
        Directory.CreateDirectory(root);
        _file = new MatrixFile(pathOverride ?? Path.Combine(root, "matrix.json"), logger, time, openTemp);
        var stored = _file.Load();
        _current = stored?.Matrix ?? MachineMatrix.Empty(4, 4);
        _names = stored?.Names ?? ImmutableDictionary<MachineId, string>.Empty;

        // A random start, so a revision the App got from an earlier process
        // is never taken for one of this process's layouts.
        _revision = Random.Shared.NextInt64(1, long.MaxValue / 2);
        _history.Enqueue(new MatrixRevision(_current, _revision));
    }

    public string FilePath => _file.FilePath;

    public MachineMatrix Current
    {
        get { lock (_gate) { return _current; } }
    }

    /// <summary>The current layout and its revision, read together.</summary>
    public MatrixRevision Snapshot()
    {
        lock (_gate)
        {
            return new MatrixRevision(_current, _revision);
        }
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
    /// Replace the layout with a user edit from the App. Names are kept for
    /// the machines that remain in the stored layout.
    /// </summary>
    /// <param name="layout">The edited layout.</param>
    /// <param name="baseRevision">The revision the edit started from.</param>
    /// <returns>
    /// <list type="bullet">
    /// <item><description><see cref="MatrixSaveOutcome.Saved"/>: the base is
    /// the current revision; stored as sent.</description></item>
    /// <item><description><see cref="MatrixSaveOutcome.Merged"/>: the base is
    /// an older revision still in the history, and peers were placed since
    /// then that the edit does not have. Stored with them (see
    /// <see cref="KeepPlacedSince"/>); with nothing to keep it is
    /// <see cref="MatrixSaveOutcome.Saved"/>.</description></item>
    /// <item><description><see cref="MatrixSaveOutcome.Stale"/>: the base is
    /// unknown (0, from an earlier process, or older than
    /// <see cref="HistoryDepth"/> changes). Nothing changes.</description></item>
    /// <item><description><see cref="MatrixSaveOutcome.WriteFailed"/>: the
    /// file could not be written. Nothing changes, in memory either, so the
    /// user can simply save again.</description></item>
    /// </list>
    /// </returns>
    public MatrixSave Save(MachineMatrix layout, long baseRevision)
    {
        ArgumentNullException.ThrowIfNull(layout);
        lock (_gate)
        {
            var stored = layout;
            var kept = 0;
            var dropped = 0;
            if (baseRevision != _revision)
            {
                var origin = _history.FirstOrDefault(h => h.Revision == baseRevision);
                if (baseRevision == 0 || origin is null)
                {
                    return new MatrixSave(MatrixSaveOutcome.Stale, _revision, 0, 0);
                }

                stored = KeepPlacedSince(origin.Matrix, layout, _current, out kept, out dropped);
            }

            var present = stored.Slots.Values.ToHashSet();
            var names = _names.Where(kvp => present.Contains(kvp.Key)).ToImmutableDictionary();
            if (!_file.TryWrite(stored, names))
            {
                return new MatrixSave(MatrixSaveOutcome.WriteFailed, _revision, 0, 0);
            }

            _unsaved = false;
            Apply(stored, names);
            var outcome = kept > 0 || dropped > 0 ? MatrixSaveOutcome.Merged : MatrixSaveOutcome.Saved;
            return new MatrixSave(outcome, _revision, kept, dropped);
        }
    }

    /// <summary>
    /// The edit (<paramref name="saved"/>) wins, plus every machine placed
    /// since <paramref name="origin"/> (in <paramref name="current"/>, not in
    /// <paramref name="origin"/>) that the edit does not have. The user could
    /// not have seen those, so leaving them out is not a removal. Each one,
    /// in reading order of its current slot:
    /// <list type="number">
    /// <item><description>took its slot over from a machine that is gone
    /// now (a reconnect under a new id, a reused ghost slot) → goes where the
    /// edit put that machine;</description></item>
    /// <item><description>otherwise → its current slot, when the edit left
    /// it empty;</description></item>
    /// <item><description>otherwise → the first empty slot in reading
    /// order;</description></item>
    /// <item><description>otherwise it is dropped (counted); it is placed
    /// again when it next connects.</description></item>
    /// </list>
    /// Machines in <paramref name="origin"/> that the edit removed stay removed.
    /// </summary>
    private static MachineMatrix KeepPlacedSince(
        MachineMatrix origin, MachineMatrix saved, MachineMatrix current, out int kept, out int dropped)
    {
        kept = 0;
        dropped = 0;
        var result = saved;
        var originIds = origin.Slots.Values.ToHashSet();
        var currentIds = current.Slots.Values.ToHashSet();
        foreach (var ((x, y), id) in current.Slots.OrderBy(kvp => kvp.Key.Y).ThenBy(kvp => kvp.Key.X))
        {
            if (originIds.Contains(id) || TryFindSlot(result, id, out _))
            {
                continue;
            }

            var previous = origin.At(x, y);
            if (previous != MachineId.None
                && !currentIds.Contains(previous)
                && TryFindSlot(result, previous, out var moved))
            {
                result = result.WithSlot(moved.X, moved.Y, id);
            }
            else if (x < result.Width && y < result.Height && result.At(x, y) == MachineId.None)
            {
                result = result.WithSlot(x, y, id);
            }
            else if (TryFindEmpty(result, out var empty))
            {
                result = result.WithSlot(empty.X, empty.Y, id);
            }
            else
            {
                dropped++;
                continue;
            }

            kept++;
        }

        return result;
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

    private static bool TryFindEmpty(MachineMatrix matrix, out (int X, int Y) slot)
    {
        for (var y = 0; y < matrix.Height; y++)
        {
            for (var x = 0; x < matrix.Width; x++)
            {
                if (matrix.At(x, y) == MachineId.None)
                {
                    slot = (x, y);
                    return true;
                }
            }
        }

        slot = default;
        return false;
    }

    // An unchanged placement still writes when the last write failed, so the
    // file catches up on the next connect.
    private void CommitIfChanged(MachineMatrix matrix, ImmutableDictionary<MachineId, string> names)
    {
        if (!ReferenceEquals(matrix, _current) || !ReferenceEquals(names, _names))
        {
            Commit(matrix, names);
        }
        else if (_unsaved)
        {
            _unsaved = !_file.TryWrite(_current, _names);
        }
    }

    // Caller holds _gate. Memory first: the session must route by its slot
    // even when the file cannot be written (#7). The write failure is
    // logged by MatrixFile and retried with the next placement.
    private void Commit(MachineMatrix matrix, ImmutableDictionary<MachineId, string> names)
    {
        Apply(matrix, names);
        _unsaved = !_file.TryWrite(matrix, names);
    }

    private void Apply(MachineMatrix matrix, ImmutableDictionary<MachineId, string> names)
    {
        _current = matrix;
        _names = names;
        _revision++;
        _history.Enqueue(new MatrixRevision(matrix, _revision));
        while (_history.Count > HistoryDepth)
        {
            _history.Dequeue();
        }
    }
}

/// <summary>A layout and the revision that identifies it.</summary>
public sealed record MatrixRevision(MachineMatrix Matrix, long Revision);

/// <summary>Result of <see cref="MatrixStore.Save"/>.</summary>
/// <param name="Outcome">What happened; see <see cref="MatrixStore.Save"/>.</param>
/// <param name="Revision">The stored layout's revision, or the current one when nothing was stored.</param>
/// <param name="Kept">Peers placed since the edit's revision that were added to it.</param>
/// <param name="Dropped">Peers placed since the edit's revision that did not fit.</param>
public readonly record struct MatrixSave(MatrixSaveOutcome Outcome, long Revision, int Kept, int Dropped);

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
