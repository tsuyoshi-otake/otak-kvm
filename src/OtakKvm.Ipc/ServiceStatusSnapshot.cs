using System.Text.Json.Serialization;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Ipc;

/// <summary>
/// Snapshot of the Service's live state, returned from <c>getState</c>.
/// Keep flat and serializer-friendly (records + primitives only) so both
/// Service and App can round-trip it over JSON.
/// </summary>
/// <remarks>
/// <see cref="Links"/> and <see cref="Listeners"/> are the connection status
/// (#14): every configured outbound link with its phase, the reason it is
/// not up and since when, and every listener that started or failed to.
/// <see cref="AgentStartedAt"/> and <see cref="AgentProcessId"/> identify the
/// process that answered, so a restarted agent shows as a new start. All four
/// are null from a Service that predates them.
/// <see cref="EasyMouseMode"/> is the Easy Mouse mode the edge gate uses
/// right now (an <c>EasyMouseMode</c> name: Enable, Ctrl, Shift or Disable;
/// a reader treats an unknown name as a newer Service's value) and is
/// changed with <c>setEasyMouseMode</c> (#48); null from a Service that
/// predates it, which cannot change it from the App.
/// </remarks>
public sealed record ServiceStatusSnapshot(
    uint SelfId,
    string SelfName,
    string? NativeEndpoint,
    string? LegacyEndpoint,
    string? MdnsInstance,
    bool CaptureEnabled,
    IReadOnlyList<PeerSnapshot> Peers,
    string LegacyCompat = "Garage",
    bool LegacySecurityCodeConfigured = false,
    string? ActiveProfile = null,
    IReadOnlyList<string>? LockedSettings = null,
    IReadOnlyList<LinkSnapshot>? Links = null,
    IReadOnlyList<ListenerSnapshot>? Listeners = null,
    DateTimeOffset? AgentStartedAt = null,
    int? AgentProcessId = null,
    string? EasyMouseMode = null);

/// <summary>
/// One configured outbound link of <see cref="ServiceStatusSnapshot.Links"/>:
/// a <see cref="LinkStatus"/> with its enums as names, which a reader parses
/// back and treats an unknown name as a newer Service's value.
/// </summary>
public sealed record LinkSnapshot(
    string Target,
    string Transport,
    string Phase,
    LinkErrorSnapshot? LastError,
    DateTimeOffset Since,
    DateTimeOffset? LastSuccess,
    DateTimeOffset? NextRetryAt,
    int Attempts)
{
    /// <summary>Copy <paramref name="status"/> for the wire.</summary>
    public static LinkSnapshot From(LinkStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return new LinkSnapshot(
            status.Target,
            status.Transport,
            status.Phase.ToString(),
            status.LastError is { } error ? new LinkErrorSnapshot(error.Kind.ToString(), error.Message) : null,
            status.Since,
            status.LastSuccess,
            status.NextRetryAt,
            status.Attempts);
    }
}

/// <summary>Why a <see cref="LinkSnapshot"/> is not up: a <see cref="LinkErrorKind"/> name and the failure's message.</summary>
public sealed record LinkErrorSnapshot(string Kind, string Message);

/// <summary>One listener of <see cref="ServiceStatusSnapshot.Listeners"/>; see <see cref="ListenerStatus"/>.</summary>
public sealed record ListenerSnapshot(
    string Name,
    string Endpoint,
    bool Up,
    int? ErrorCode,
    string? Error)
{
    /// <summary>Copy <paramref name="status"/> for the wire.</summary>
    public static ListenerSnapshot From(ListenerStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return new ListenerSnapshot(status.Name, status.Endpoint, status.Up, status.ErrorCode, status.Error);
    }
}

/// <summary>
/// One entry returned by <c>listProfiles</c>.
/// </summary>
public sealed record ProfileSummary(
    string Name,
    bool IsActive,
    int OutboundPeerCount,
    string LegacyCompat);

/// <summary>
/// The profile settings the App edits, so they can round-trip through IPC
/// without pulling the Service DLL into the App process.
/// </summary>
/// <remarks>
/// Security codes travel one way only. <c>getProfile</c> never returns them:
/// <see cref="LegacySecurityCode"/> is null and
/// <see cref="LegacySecurityCodeSet"/> says whether one is stored. In
/// <c>saveProfile</c> a non-empty code replaces the stored one, while a null
/// code with <see cref="LegacySecurityCodeSet"/> true keeps it and with false
/// clears it. <see cref="ProfileOutboundPeer.SecurityCode"/> works the same,
/// matched to the stored peer by host and port.
/// </remarks>
public sealed record ProfileBody(
    string? LegacySecurityCode,
    string LegacyCompat,
    int LegacyListenPort,
    int NativeListenPort,
    bool CaptureInput,
    bool AdvertiseMdns,
    string? SelfNameOverride,
    IReadOnlyList<ProfileOutboundPeer> OutboundLegacyPeers,
    IReadOnlyDictionary<string, string>? IpMappings = null,
    bool LegacySecurityCodeSet = false);

/// <summary>One outbound MWB peer of a <see cref="ProfileBody"/>; see its remarks for the code rules.</summary>
public sealed record ProfileOutboundPeer(
    string Host,
    int Port,
    string? Compat,
    string? SecurityCode,
    string? DisplayName,
    bool SecurityCodeSet = false);

/// <summary>
/// Snapshot of one attached peer.
/// </summary>
public sealed record PeerSnapshot(
    uint Id,
    string Name,
    string Kind,
    string State);

/// <summary>
/// Snapshot of one paired peer persisted in peers.json. Returned by
/// <c>listPeers</c>; a superset of runtime <see cref="PeerSnapshot"/>
/// because paired peers may be offline.
/// </summary>
public sealed record PairedPeerSnapshot(
    uint Id,
    string Name,
    string FingerprintHex,
    long PairedAtUnixSeconds);

/// <summary>
/// Returned by <c>beginInvite</c>; contains the PIN to display and the
/// UTC expiry time so the UI can show a countdown.
/// </summary>
public sealed record InvitationSnapshot(
    string Pin,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Returned by <c>joinPeer</c>; tells the UI whether pairing succeeded
/// and — on failure — why.
/// </summary>
public sealed record JoinResult(
    bool Paired,
    string? RemoteName,
    string? RemoteFingerprintHex,
    string? Reason);

/// <summary>
/// Snapshot of the current <c>MachineMatrix</c> for the Matrix editor UI.
/// Slot list is serializer-friendly: ordered list of (X, Y, MachineId,
/// DisplayName). Empty cells are not included.
/// </summary>
/// <param name="Revision">
/// Identifies this layout. <c>saveMatrix</c> sends back the revision the
/// edit started from, so the Service can keep peers it placed meanwhile
/// (#12). 0 = unknown (a Service or App from before revisions).
/// </param>
public sealed record MatrixSnapshot(
    int Width,
    int Height,
    IReadOnlyList<MatrixSlot> Slots,
    long Revision = 0);

public sealed record MatrixSlot(int X, int Y, uint MachineId, string DisplayName, bool IsSelf);

/// <summary>What <c>saveMatrix</c> did with a layout.</summary>
public enum MatrixSaveOutcome
{
    /// <summary>Stored as sent.</summary>
    Saved,

    /// <summary>
    /// Stored, plus the peers the Service placed after the edit's revision
    /// that the layout did not have. Reload to see what was stored.
    /// </summary>
    Merged,

    /// <summary>
    /// Not stored: the edit's revision is unknown to the Service (too old,
    /// from before a restart, or 0). Reload and edit again.
    /// </summary>
    Stale,

    /// <summary>Not stored: the layout is malformed (for example a machine in two slots).</summary>
    Invalid,

    /// <summary>Not stored: matrix.json could not be written. Nothing changed.</summary>
    WriteFailed,
}

/// <summary>
/// Returned by <c>saveMatrix</c>. <see cref="Outcome"/> is a
/// <see cref="MatrixSaveOutcome"/> name; a reader treats a name it does not
/// know as not stored.
/// </summary>
/// <param name="Revision">The stored layout's revision, or the current one when nothing was stored.</param>
/// <param name="Detail">Why a layout was not stored, for the UI.</param>
public sealed record MatrixSaveResult(string Outcome, long Revision, string? Detail = null)
{
    public static MatrixSaveResult From(MatrixSaveOutcome outcome, long revision, string? detail = null) =>
        new(outcome.ToString(), revision, detail);

    /// <summary>The outcome, or <see langword="null"/> for a name this build does not know (exact names only, never numbers).</summary>
    [JsonIgnore]
    public MatrixSaveOutcome? ParsedOutcome =>
        Enum.GetNames<MatrixSaveOutcome>().Contains(Outcome, StringComparer.Ordinal)
            ? Enum.Parse<MatrixSaveOutcome>(Outcome)
            : null;
}
