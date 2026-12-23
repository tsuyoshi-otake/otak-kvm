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
    private MachineMatrix _current;
    private ImmutableDictionary<MachineId, string> _names;
    private long _revision;

    // When each machine in _current was last seen connected, to within
    // SeenResolution. Every machine in _current has an entry.
    private ImmutableDictionary<MachineId, DateTimeOffset> _seen;

    // Peers put in a free slot because every slot of their name was held by
    // a live session (an MWB reconnect that overlaps the old session). Each
    // moves into such a slot once its session is gone (#11). In memory only.
    private ImmutableHashSet<MachineId> _waiting = ImmutableHashSet<MachineId>.Empty;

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
        _current = stored?.Matrix ?? MachineMatrix.Empty(4, 4);
        _names = stored?.Names ?? ImmutableDictionary<MachineId, string>.Empty;

        // A machine from a file without LastSeen counts as seen now, so its
        // retention starts with this version rather than at once. That time
        // goes into the file with the next connect; otherwise every restart
        // would start the retention over.
        var storedSeen = stored?.LastSeen ?? ImmutableDictionary<MachineId, DateTimeOffset>.Empty;
        _seen = SeenFor(_current, storedSeen, time.GetUtcNow());
        _unsaved = !ReferenceEquals(_seen, storedSeen);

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
            var names = (editNames ?? []).Where(kvp => present.Contains(kvp.Key)).ToImmutableDictionary()
                .SetItems(_names.Where(kvp => present.Contains(kvp.Key)));
            var seen = SeenFor(stored, _seen, _time.GetUtcNow());
            if (!_file.TryWrite(stored, names, seen))
            {
                return new MatrixSave(MatrixSaveOutcome.WriteFailed, _revision, 0, 0);
            }

            _unsaved = false;
            Apply(stored, names, seen);

            // A machine the user placed stays where they put it; one only
            // merged in (placed after the editor opened) may still move.
            _waiting = _waiting.Except(layout.Slots.Values);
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
            var matrix = _current;
            var names = _names;
            var seen = Touch(_seen, peerId, now);
            if (selfId != MachineId.None && !matrix.Slots.Values.Contains(selfId))
            {
                matrix = matrix.WithSlot(0, 0, selfId);
            }

            matrix = RemoveGhosts(matrix, names, ref seen, selfId, peerId, isConnected, now);

            if (TryFindSlot(matrix, peerId, out var existing))
            {
                if (name is not null && (!names.TryGetValue(peerId, out var known) || known != name))
                {
                    names = names.SetItem(peerId, name);
                }

                if (name is not null
                    && _waiting.Contains(peerId)
                    && FindSameName(matrix, names, name, selfId, peerId, isConnected, out _) is { } freed)
                {
                    Commit(
                        matrix.WithoutSlot(existing.X, existing.Y).WithSlot(freed.X, freed.Y, peerId),
                        names.Remove(freed.Id),
                        seen,
                        now);
                    _waiting = _waiting.Remove(peerId);
                    return new PeerPlacement(PeerPlacementKind.MovedToSameName, freed.X, freed.Y, freed.Id);
                }

                CommitIfChanged(matrix, names, seen, now);
                return new PeerPlacement(PeerPlacementKind.AlreadyPresent, existing.X, existing.Y);
            }

            var nameHeldByLive = false;
            if (name is not null)
            {
                if (FindSameName(matrix, names, name, selfId, peerId, isConnected, out nameHeldByLive) is { } free)
                {
                    Commit(
                        matrix.WithSlot(free.X, free.Y, peerId),
                        names.Remove(free.Id).SetItem(peerId, name),
                        seen,
                        now);
                    return new PeerPlacement(PeerPlacementKind.ReplacedSameName, free.X, free.Y, free.Id);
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

                    Commit(matrix.WithSlot(x, y, peerId), names, seen, now);
                    if (nameHeldByLive)
                    {
                        _waiting = _waiting.Add(peerId);
                    }

                    return empty
                        ? new PeerPlacement(PeerPlacementKind.PlacedEmpty, x, y)
                        : new PeerPlacement(PeerPlacementKind.ReplacedStale, x, y, occupant);
                }
            }

            CommitIfChanged(matrix, names, seen, now);
            return new PeerPlacement(PeerPlacementKind.NoRoom);
        }
    }

    /// <summary>
    /// The first slot in reading order, other than self's and
    /// <paramref name="peerId"/>'s, remembered under <paramref name="name"/>
    /// whose machine is not connected; <see langword="null"/> when there is
    /// none. <paramref name="heldByLive"/> says whether such slots exist but
    /// all belong to live sessions.
    /// </summary>
    private static (int X, int Y, MachineId Id)? FindSameName(
        MachineMatrix matrix,
        ImmutableDictionary<MachineId, string> names,
        string name,
        MachineId selfId,
        MachineId peerId,
        Func<MachineId, bool> isConnected,
        out bool heldByLive)
    {
        heldByLive = false;
        foreach (var ((x, y), id) in matrix.Slots.OrderBy(kvp => kvp.Key.Y).ThenBy(kvp => kvp.Key.X))
        {
            if (id == selfId
                || id == peerId
                || !names.TryGetValue(id, out var slotName)
                || !string.Equals(slotName, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!isConnected(id))
            {
                heldByLive = false;
                return (x, y, id);
            }

            heldByLive = true;
        }

        return null;
    }

    /// <summary>
    /// Marks the connected machines in <paramref name="matrix"/> as seen now
    /// and takes out nameless ones that are not connected and were last seen
    /// <see cref="GhostRetention"/> ago or more (an MWB id from before names
    /// were stored, or a machine whose id changed). Self and
    /// <paramref name="peerId"/> stay. Named machines stay: the user placed
    /// them, and the same name takes the slot back when it reconnects.
    /// </summary>
    private MachineMatrix RemoveGhosts(
        MachineMatrix matrix,
        ImmutableDictionary<MachineId, string> names,
        ref ImmutableDictionary<MachineId, DateTimeOffset> seen,
        MachineId selfId,
        MachineId peerId,
        Func<MachineId, bool> isConnected,
        DateTimeOffset now)
    {
        List<MachineId>? removed = null;
        foreach (var ((x, y), id) in matrix.Slots.OrderBy(kvp => kvp.Key.Y).ThenBy(kvp => kvp.Key.X))
        {
            if (id == MachineId.None || id == selfId || id == peerId)
            {
                continue;
            }

            if (isConnected(id))
            {
                seen = Touch(seen, id, now);
                continue;
            }

            if (names.ContainsKey(id) || !seen.TryGetValue(id, out var last) || now - last < GhostRetention)
            {
                continue;
            }

            matrix = matrix.WithoutSlot(x, y);
            (removed ??= []).Add(id);
        }

        if (removed is not null)
        {
            _logger.LogInformation(
                KvmLogEvents.MatrixGhostsRemoved,
                "Matrix: removed {Count} nameless machine(s) not connected for {RetentionDays} days or more: {Ids}",
                removed.Count,
                (int)GhostRetention.TotalDays,
                string.Join(", ", removed));
        }

        return matrix;
    }

    private static ImmutableDictionary<MachineId, DateTimeOffset> Touch(
        ImmutableDictionary<MachineId, DateTimeOffset> seen, MachineId id, DateTimeOffset now) =>
        seen.TryGetValue(id, out var last) && now - last < SeenResolution ? seen : seen.SetItem(id, now);

    // Entries for exactly the machines in the matrix: dropped ones lose
    // theirs, new ones count as seen now. The same instance when nothing
    // changes.
    private static ImmutableDictionary<MachineId, DateTimeOffset> SeenFor(
        MachineMatrix matrix, ImmutableDictionary<MachineId, DateTimeOffset> seen, DateTimeOffset now)
    {
        var present = matrix.Slots.Values.Where(id => id != MachineId.None).ToHashSet();
        var result = seen;
        foreach (var id in seen.Keys)
        {
            if (!present.Contains(id))
            {
                result = result.Remove(id);
            }
        }

        foreach (var id in present)
        {
            if (!result.ContainsKey(id))
            {
                result = result.Add(id, now);
            }
        }

        return result;
    }

    private static bool SameEntries(
        ImmutableDictionary<MachineId, DateTimeOffset> a, ImmutableDictionary<MachineId, DateTimeOffset> b) =>
        a.Count == b.Count && a.All(kvp => b.TryGetValue(kvp.Key, out var other) && other == kvp.Value);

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
    private void CommitIfChanged(
        MachineMatrix matrix,
        ImmutableDictionary<MachineId, string> names,
        ImmutableDictionary<MachineId, DateTimeOffset> seen,
        DateTimeOffset now)
    {
        seen = SeenFor(matrix, seen, now);
        if (!ReferenceEquals(matrix, _current) || !ReferenceEquals(names, _names) || !SameEntries(seen, _seen))
        {
            Commit(matrix, names, seen, now);
        }
        else if (_unsaved)
        {
            _unsaved = !_file.TryWrite(_current, _names, _seen);
        }
    }

    // Caller holds _gate. Memory first: the session must route by its slot
    // even when the file cannot be written (#7). The write failure is
    // logged by MatrixFile and retried with the next placement.
    private void Commit(
        MachineMatrix matrix,
        ImmutableDictionary<MachineId, string> names,
        ImmutableDictionary<MachineId, DateTimeOffset> seen,
        DateTimeOffset now)
    {
        seen = SeenFor(matrix, seen, now);
        Apply(matrix, names, seen);
        _unsaved = !_file.TryWrite(matrix, names, seen);
    }

    private void Apply(
        MachineMatrix matrix,
        ImmutableDictionary<MachineId, string> names,
        ImmutableDictionary<MachineId, DateTimeOffset> seen)
    {
        _current = matrix;
        _names = names;
        _seen = seen;
        _waiting = _waiting.Intersect(matrix.Slots.Values);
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
