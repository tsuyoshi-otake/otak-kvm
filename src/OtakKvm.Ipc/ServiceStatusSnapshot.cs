namespace OtakKvm.Ipc;

/// <summary>
/// Snapshot of the Service's live state, returned from <c>getState</c>.
/// Keep flat and serializer-friendly (records + primitives only) so both
/// Service and App can round-trip it over JSON.
/// </summary>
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
    string? ActiveProfile = null);

/// <summary>
/// One entry returned by <c>listProfiles</c>.
/// </summary>
public sealed record ProfileSummary(
    string Name,
    bool IsActive,
    int OutboundPeerCount,
    string LegacyCompat);

/// <summary>
/// Full profile body as stored on disk. Mirrors the Service's
/// <c>OtakKvmOptions</c> (with <c>LegacyOutboundPeer</c> entries nested),
/// so it can round-trip through IPC without pulling the Service DLL into
/// the App process.
/// </summary>
public sealed record ProfileBody(
    string? LegacySecurityCode,
    string LegacyCompat,
    int LegacyListenPort,
    int NativeListenPort,
    bool CaptureInput,
    bool AdvertiseMdns,
    string? SelfNameOverride,
    IReadOnlyList<ProfileOutboundPeer> OutboundLegacyPeers,
    IReadOnlyDictionary<string, string>? IpMappings = null);

public sealed record ProfileOutboundPeer(
    string Host,
    int Port,
    string? Compat,
    string? SecurityCode,
    string? DisplayName);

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
public sealed record MatrixSnapshot(
    int Width,
    int Height,
    IReadOnlyList<MatrixSlot> Slots);

public sealed record MatrixSlot(int X, int Y, uint MachineId, string DisplayName, bool IsSelf);
