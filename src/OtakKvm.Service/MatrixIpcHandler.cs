using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Ipc;

namespace OtakKvm.Service;

/// <summary>
/// The <c>getMatrix</c> and <c>saveMatrix</c> IPC methods: the layout the
/// App's 配置 page edits, read together with its revision, and the save of
/// an edit through <see cref="MatrixStore.Save"/> (#12).
/// </summary>
/// <remarks>
/// A save is never a silent success or a bare error: every request returns
/// a <see cref="MatrixSaveResult"/> and is logged as
/// <see cref="KvmLogEvents.MatrixSaved"/>. A malformed layout (a missing
/// member, two slots at one place, a machine in two slots, a slot outside
/// the size) is <see cref="MatrixSaveOutcome.Invalid"/> with the reason, so
/// the App can show it. Who may call is the pipe's rule (<c>PipeAccess</c>),
/// the same as for the other control methods.
/// </remarks>
internal sealed class MatrixIpcHandler
{
    private readonly MatrixStore _store;
    private readonly MachineId _selfId;
    private readonly string _selfName;
    private readonly Func<IEnumerable<IPeer>> _livePeers;
    private readonly ILogger _logger;

    /// <param name="livePeers">The connected peers; their names win over the stored ones.</param>
    public MatrixIpcHandler(
        MatrixStore store, MachineId selfId, string selfName, Func<IEnumerable<IPeer>> livePeers, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(selfName);
        ArgumentNullException.ThrowIfNull(livePeers);
        _store = store;
        _selfId = selfId;
        _selfName = selfName;
        _livePeers = livePeers;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// <c>getMatrix</c>: the current layout in reading order, each slot with
    /// a display name (this PC's name, a connected peer's, the stored one, or
    /// the id in hex), and the layout's revision.
    /// </summary>
    public Task<MatrixSnapshot> GetAsync(JsonElement? parameters, CancellationToken ct)
    {
        var (matrix, revision) = _store.Snapshot();
        var live = _livePeers().ToArray();
        var slots = matrix.Slots
            .OrderBy(kvp => kvp.Key.Y).ThenBy(kvp => kvp.Key.X)
            .Select(kvp =>
            {
                var id = kvp.Value;
                var isSelf = id == _selfId;
                var displayName = isSelf
                    ? _selfName
                    : live.FirstOrDefault(p => p.Id == id)?.DisplayName
                        ?? _store.NameOf(id)
                        ?? UnknownName(id);
                return new MatrixSlot(kvp.Key.X, kvp.Key.Y, id.Value, displayName, isSelf);
            })
            .ToArray();
        return Task.FromResult(new MatrixSnapshot(matrix.Width, matrix.Height, slots, revision));
    }

    /// <summary>What <c>getMatrix</c> shows for a machine without a known name.</summary>
    internal static string UnknownName(MachineId id) => $"0x{id.Value:X8}";

    /// <summary>
    /// <c>saveMatrix</c>: store the <c>layout</c> member, edited from its
    /// <see cref="MatrixSnapshot.Revision"/>. See <see cref="MatrixStore.Save"/>
    /// for the outcomes; a layout that cannot be read is
    /// <see cref="MatrixSaveOutcome.Invalid"/> and changes nothing.
    /// </summary>
    public Task<MatrixSaveResult> SaveAsync(JsonElement? parameters, CancellationToken ct)
    {
        long baseRevision = 0;
        MachineMatrix layout;
        IReadOnlyDictionary<MachineId, string> names;
        try
        {
            if (parameters is not { ValueKind: JsonValueKind.Object } p
                || !p.TryGetProperty("layout", out var layoutMember))
            {
                throw new ArgumentException("The request has no layout.");
            }

            baseRevision = IpcPayloadReader.ReadMatrixRevision(layoutMember);
            layout = IpcPayloadReader.ReadMatrix(layoutMember);
            names = IpcPayloadReader.ReadMatrixNames(layoutMember);
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException
            or InvalidOperationException or FormatException)
        {
            var current = _store.Snapshot().Revision;
            Log(LogLevel.Warning, ex, MatrixSaveOutcome.Invalid, 0, 0, 0, baseRevision, current, 0, 0);
            return Task.FromResult(MatrixSaveResult.From(MatrixSaveOutcome.Invalid, current, ex.Message));
        }

        var result = _store.Save(layout, baseRevision, names.Where(kvp => kvp.Key != _selfId));
        Log(
            result.Outcome == MatrixSaveOutcome.WriteFailed ? LogLevel.Warning : LogLevel.Information,
            exception: null,
            result.Outcome,
            layout.Width,
            layout.Height,
            layout.Slots.Count,
            baseRevision,
            result.Revision,
            result.Kept,
            result.Dropped);
        var detail = result.Outcome == MatrixSaveOutcome.WriteFailed
            ? "matrix.json could not be written."
            : null;
        return Task.FromResult(MatrixSaveResult.From(result.Outcome, result.Revision, detail));
    }

    private void Log(
        LogLevel level,
        Exception? exception,
        MatrixSaveOutcome outcome,
        int width,
        int height,
        int slotCount,
        long baseRevision,
        long revision,
        int kept,
        int dropped) =>
        _logger.Log(
            level,
            KvmLogEvents.MatrixSaved,
            exception,
            "Matrix save {Outcome}: {Width}x{Height}, {SlotCount} slots, base revision {BaseRevision}, revision {Revision}, kept {Kept}, dropped {Dropped}",
            outcome.ToString(),
            width,
            height,
            slotCount,
            baseRevision,
            revision,
            kept,
            dropped);
}
