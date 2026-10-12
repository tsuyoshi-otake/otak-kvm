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
    string? ActiveProfile = null,
    IReadOnlyList<string>? LockedSettings = null);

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
public sealed record MatrixSnapshot(
    int Width,
    int Height,
    IReadOnlyList<MatrixSlot> Slots);

public sealed record MatrixSlot(int X, int Y, uint MachineId, string DisplayName, bool IsSelf);
