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
