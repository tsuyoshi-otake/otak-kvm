using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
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
/// <para>Each slot also remembers when its machine was last seen connected
/// (<c>LastSeen</c> in matrix.json). A nameless machine that has not been
/// connected for <see cref="GhostRetention"/> loses its slot (#11).</para>
/// <para>Every change gets a new <see cref="MatrixRevision.Revision"/>. The
/// App sends back the revision its edit started from, and a save from an
/// older revision keeps the peers placed in between (<see cref="Save"/>,
/// #12).</para>
/// </remarks>
public sealed class MatrixStore
{
    /// <summary>How many earlier layouts a save from an older revision can still be merged against.</summary>
    internal const int HistoryDepth = 32;

    /// <summary>How long a nameless machine that is not connected keeps its slot (#11).</summary>
    internal static readonly TimeSpan GhostRetention = TimeSpan.FromDays(7);

    /// <summary>
    /// How old a last-seen time gets before a connect refreshes it, so a
    /// peer that connects often rewrites matrix.json at most once a day.
    /// </summary>
    internal static readonly TimeSpan SeenResolution = TimeSpan.FromDays(1);

    private readonly MatrixFile _file;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();

    // Layouts by revision, oldest first; the last one is _current.
    private readonly Queue<MatrixRevision> _history = new();
    private MatrixRevision _current;
    private ImmutableDictionary<MachineId, string> _names;

    // When each machine in _current was last seen connected, to within
    // SeenResolution. Every machine in _current has an entry.
    private ImmutableDictionary<MachineId, DateTimeOffset> _seen;

    // Peers put in a free slot because every slot of their name was held by
    // a live session (an MWB reconnect that overlaps the old session). Each
    // moves into such a slot once its session is gone (#11). In memory only.
    private readonly HashSet<MachineId> _waiting = [];

    // The file is behind memory: the last write failed, or the file lacked
    // last-seen times for some machines.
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
        _logger = logger ?? NullLogger.Instance;
        _time = time;
        _file = new MatrixFile(pathOverride ?? Path.Combine(root, "matrix.json"), logger, time, openTemp);
        var stored = _file.Load();

        // A random start, so a revision the App got from an earlier process
        // is never taken for one of this process's layouts.
        _current = new MatrixRevision(
            stored?.Matrix ?? MachineMatrix.Empty(4, 4), Random.Shared.NextInt64(1, long.MaxValue / 2));
        _history.Enqueue(_current);
        _names = stored?.Names ?? ImmutableDictionary<MachineId, string>.Empty;

        // A machine from a file without LastSeen counts as seen now, so its
        // retention starts with this version rather than at once. That time
        // goes into the file with the next connect; otherwise every restart
        // would start the retention over.
        var storedSeen = stored?.LastSeen ?? ImmutableDictionary<MachineId, DateTimeOffset>.Empty;
        _seen = SeenFor(_current.Matrix, storedSeen, time.GetUtcNow());
        _unsaved = !ReferenceEquals(_seen, storedSeen);
    }

    public string FilePath => _file.FilePath;

    public MachineMatrix Current => Snapshot().Matrix;

    /// <summary>The current layout and its revision, read together.</summary>
    public MatrixRevision Snapshot()
    {
        lock (_gate)
        {
            return _current;
        }
    }

    /// <summary>Last known display name of a machine placed in the matrix.</summary>
    public string? NameOf(MachineId id)
    {
        lock (_gate)
        {
            return _names.GetValueOrDefault(id);
        }
    }

    /// <summary>
    /// Replace the layout with a user edit from the App. Names are kept for
    /// the machines that remain in the stored layout; a machine put back after
    /// it was removed has none here, so it takes the one the edit shows
    /// (without a name its slot counts as a ghost once it is offline).
    /// </summary>
    /// <param name="layout">The edited layout.</param>
    /// <param name="baseRevision">The revision the edit started from.</param>
    /// <param name="editNames">Names in the edit, used only for machines this store has no name for.</param>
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
    public MatrixSave Save(
        MachineMatrix layout, long baseRevision, IEnumerable<KeyValuePair<MachineId, string>>? editNames = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        lock (_gate)
        {
            if (_history.FirstOrDefault(h => h.Revision == baseRevision) is not { } origin)
            {
                return new MatrixSave(MatrixSaveOutcome.Stale, _current.Revision, 0, 0);
            }

            // Nothing was placed since when the base is the current revision.
            var stored = KeepPlacedSince(origin.Matrix, layout, _current.Matrix, out var kept, out var dropped);
            var present = stored.Slots.Values.ToHashSet();
            var names = (editNames ?? []).Where(kvp => present.Contains(kvp.Key)).ToImmutableDictionary()
                .SetItems(_names.Where(kvp => present.Contains(kvp.Key)));
            var seen = SeenFor(stored, _seen, _time.GetUtcNow());
            if (!_file.TryWrite(stored, names, seen))
            {
                return new MatrixSave(MatrixSaveOutcome.WriteFailed, _current.Revision, 0, 0);
            }

            _unsaved = false;
            Apply(stored, names, seen);

            // A machine the user placed stays where they put it; one only
            // merged in (placed after the editor opened) may still move.
            _waiting.ExceptWith(layout.Slots.Values);
            var outcome = kept > 0 || dropped > 0 ? MatrixSaveOutcome.Merged : MatrixSaveOutcome.Saved;
            return new MatrixSave(outcome, _current.Revision, kept, dropped);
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
        foreach (var ((x, y), id) in current.Slots.OrderBy(kvp => (kvp.Key.Y, kvp.Key.X)))
        {
            if (originIds.Contains(id) || result.Slots.ContainsValue(id))
            {
                continue;
            }

            var previous = origin.At(x, y);
            if (previous != MachineId.None
                && !current.Slots.ContainsValue(previous)
                && FindSlot(result, previous) is { } moved)
            {
                result = result.WithSlot(moved.X, moved.Y, id);
            }
            else if (x < result.Width && y < result.Height && result.At(x, y) == MachineId.None)
            {
                result = result.WithSlot(x, y, id);
            }
            else if (FindCell(result, occupant => occupant == MachineId.None) is { } empty)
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
    /// without the user opening the layout editor. First the peer, and every
    /// connected machine in the matrix, is marked as seen now; nameless
    /// machines that are not connected and were last seen
    /// <see cref="GhostRetention"/> ago or more lose their slot (4005).
    /// Then, first match wins:
    /// <list type="number">
    /// <item>self or <see cref="MachineId.None"/> → <see cref="PeerPlacementKind.Ignored"/>;</item>
    /// <item>self is anchored at (0,0) when it has no slot yet;</item>
    /// <item>the id already has a slot → left where it is (name refreshed),
    ///       unless it waits for its name's slot and one is free now →
    ///       <see cref="PeerPlacementKind.MovedToSameName"/>;</item>
    /// <item>slots remembered under the same display name (case-insensitive)
    ///       → the new id takes the first one in reading order whose machine
    ///       is not connected; a live one is never taken;</item>
    /// <item>the first slot in reading order that is empty, or holds a
    ///       nameless id that is not connected (a ghost from before names
    ///       were stored). When live sessions held every slot of its name,
    ///       the peer waits to move into one (rule 3);</item>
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
            var now = _time.GetUtcNow();
            var matrix = _current.Matrix;
            var names = name is null || _names.GetValueOrDefault(peerId) == name
                ? _names
                : _names.SetItem(peerId, name);
            var seen = Touch(_seen, peerId, now);
            if (selfId != MachineId.None && !matrix.Slots.ContainsValue(selfId))
            {
                matrix = matrix.WithSlot(0, 0, selfId);
            }

            // Ghosts are MWB ids from before names were stored, or machines
            // whose id changed. Named machines stay: the user placed them, and
            // the same name takes the slot back when it reconnects.
            var removed = new List<MachineId>();
            foreach (var ((x, y), id) in matrix.Slots.OrderBy(kvp => (kvp.Key.Y, kvp.Key.X)))
            {
                if (id == MachineId.None || id == selfId || id == peerId)
                {
                    continue;
                }

                if (isConnected(id))
                {
                    seen = Touch(seen, id, now);
                }
                else if (!names.ContainsKey(id) && now - seen[id] >= GhostRetention)
                {
                    matrix = matrix.WithoutSlot(x, y);
                    removed.Add(id);
                }
            }

            if (removed.Count > 0)
            {
                _logger.LogInformation(
                    KvmLogEvents.MatrixGhostsRemoved,
                    "Matrix: removed {Count} nameless machine(s) not connected for {RetentionDays} days or more: {Ids}",
                    removed.Count,
                    (int)GhostRetention.TotalDays,
                    string.Join(", ", removed));
            }

            var existing = FindSlot(matrix, peerId);
            var takesSameName = name is not null && (existing is null || _waiting.Contains(peerId));
            var sameName = matrix.Slots
                .Where(kvp => takesSameName
                    && kvp.Value != selfId
                    && kvp.Value != peerId
                    && string.Equals(names.GetValueOrDefault(kvp.Value), name, StringComparison.OrdinalIgnoreCase))
                .OrderBy(kvp => (kvp.Key.Y, kvp.Key.X))
                .ToList();
            foreach (var ((x, y), id) in sameName)
            {
                if (isConnected(id))
                {
                    continue;
                }

                if (existing is { } interim)
                {
                    matrix = matrix.WithoutSlot(interim.X, interim.Y);
                    _waiting.Remove(peerId);
                }

                Commit(matrix.WithSlot(x, y, peerId), names.Remove(id), seen, now);
                return new PeerPlacement(
                    existing is null ? PeerPlacementKind.ReplacedSameName : PeerPlacementKind.MovedToSameName, x, y, id);
            }

            if (existing is { } slot)
            {
                Commit(matrix, names, seen, now);
                return new PeerPlacement(PeerPlacementKind.AlreadyPresent, slot.X, slot.Y);
            }

            var free = FindCell(matrix, occupant => occupant == MachineId.None
                || (occupant != selfId && !names.ContainsKey(occupant) && !isConnected(occupant)));
            if (free is not { } cell)
            {
                // The name is stored only for a peer that has a slot.
                Commit(matrix, _names, seen, now);
                return new PeerPlacement(PeerPlacementKind.NoRoom);
            }

            Commit(matrix.WithSlot(cell.X, cell.Y, peerId), names, seen, now);
            if (sameName.Count > 0)
            {
                _waiting.Add(peerId);
            }

            return new PeerPlacement(
                cell.Occupant == MachineId.None ? PeerPlacementKind.PlacedEmpty : PeerPlacementKind.ReplacedStale,
                cell.X,
                cell.Y,
                cell.Occupant);
        }
    }

    // A machine without an entry gets one from SeenFor, once it has a slot.
    private static ImmutableDictionary<MachineId, DateTimeOffset> Touch(
        ImmutableDictionary<MachineId, DateTimeOffset> seen, MachineId id, DateTimeOffset now) =>
        seen.TryGetValue(id, out var last) && now - last >= SeenResolution ? seen.SetItem(id, now) : seen;

    // Entries for exactly the machines in the matrix: dropped ones lose
    // theirs, new ones count as seen now. The same instance when nothing
    // changes.
    private static ImmutableDictionary<MachineId, DateTimeOffset> SeenFor(
        MachineMatrix matrix, ImmutableDictionary<MachineId, DateTimeOffset> seen, DateTimeOffset now)
    {
        var present = matrix.Slots.Values.Where(id => id != MachineId.None).ToHashSet();
        return seen
            .RemoveRange(seen.Keys.Where(id => !present.Contains(id)))
            .AddRange(present.Where(id => !seen.ContainsKey(id)).Select(id => KeyValuePair.Create(id, now)));
    }

    private static (int X, int Y)? FindSlot(MachineMatrix matrix, MachineId id) =>
        matrix.Slots.Where(kvp => kvp.Value == id).Select(kvp => ((int X, int Y)?)kvp.Key).FirstOrDefault();

    /// <summary>The first cell in reading order whose occupant (None when empty) is accepted.</summary>
    private static (int X, int Y, MachineId Occupant)? FindCell(MachineMatrix matrix, Func<MachineId, bool> accepts)
    {
        for (var y = 0; y < matrix.Height; y++)
        {
            for (var x = 0; x < matrix.Width; x++)
            {
                var occupant = matrix.At(x, y);
                if (accepts(occupant))
                {
                    return (x, y, occupant);
                }
            }
        }

        return null;
    }

    // Caller holds _gate. Memory first: the session must route by its slot
    // even when the file cannot be written (#7). The write failure is
    // logged by MatrixFile and retried with the next placement, even an
    // unchanged one, so the file catches up on the next connect.
    private void Commit(
        MachineMatrix matrix,
        ImmutableDictionary<MachineId, string> names,
        ImmutableDictionary<MachineId, DateTimeOffset> seen,
        DateTimeOffset now)
    {
        seen = SeenFor(matrix, seen, now);
        if (!ReferenceEquals(matrix, _current.Matrix)
            || !ReferenceEquals(names, _names)
            || !ReferenceEquals(seen, _seen))
        {
            Apply(matrix, names, seen);
        }
        else if (!_unsaved)
        {
            return;
        }

        _unsaved = !_file.TryWrite(matrix, names, seen);
    }

    private void Apply(
        MachineMatrix matrix,
        ImmutableDictionary<MachineId, string> names,
        ImmutableDictionary<MachineId, DateTimeOffset> seen)
    {
        _current = new MatrixRevision(matrix, _current.Revision + 1);
        _names = names;
        _seen = seen;
        _waiting.IntersectWith(matrix.Slots.Values);
        _history.Enqueue(_current);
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

    /// <summary>
    /// A peer placed in a free slot while live sessions held every slot of
    /// its name moved into one of those once its session was gone; its
    /// interim slot is now empty (#11).
    /// </summary>
    MovedToSameName,
}

/// <param name="Kind">Which rule placed the peer.</param>
/// <param name="X">Slot column, or -1 when not placed.</param>
/// <param name="Y">Slot row, or -1 when not placed.</param>
/// <param name="Replaced">Previous occupant of the slot, or <see cref="MachineId.None"/>.</param>
public readonly record struct PeerPlacement(
    PeerPlacementKind Kind, int X = -1, int Y = -1, MachineId Replaced = default);
