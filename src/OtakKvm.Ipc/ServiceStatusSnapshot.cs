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
    IReadOnlyList<PeerSnapshot> Peers);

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
