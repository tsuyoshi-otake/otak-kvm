using System.Text.Json;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.Ipc;

/// <summary>
/// Strongly-typed convenience wrapper around <see cref="NdjsonRpcClient"/>
/// for the App side. Exposes the methods that the tray UI needs without
/// forcing the caller to spell out JSON.
/// </summary>
public sealed class OtakKvmServiceClient : IAsyncDisposable
{
    private readonly NdjsonRpcClient _rpc;

    private OtakKvmServiceClient(NdjsonRpcClient rpc)
    {
        _rpc = rpc;
    }

    public static async Task<OtakKvmServiceClient> ConnectAsync(
        TimeSpan? connectTimeout = null,
        CancellationToken ct = default,
        string? pipeName = null)
    {
        var rpc = await NdjsonRpcClient.ConnectAsync(
            pipeName ?? OtakKvmIpcConstants.PipeName, connectTimeout, ct).ConfigureAwait(false);
        return new OtakKvmServiceClient(rpc);
    }

    /// <summary>Service health check. Returns "pong".</summary>
    public Task<string> PingAsync(CancellationToken ct = default) =>
        _rpc.CallAsync<string>("ping", null, ct);

    /// <summary>
    /// Full service snapshot: self id/name, listener endpoints, peers.
    /// </summary>
    public Task<ServiceStatusSnapshot> GetStateAsync(CancellationToken ct = default) =>
        _rpc.CallAsync<ServiceStatusSnapshot>("getState", null, ct);

    /// <summary>List every paired peer in <c>peers.json</c>.</summary>
    public Task<IReadOnlyList<PairedPeerSnapshot>> ListPairedPeersAsync(CancellationToken ct = default) =>
        _rpc.CallAsync<IReadOnlyList<PairedPeerSnapshot>>("listPairedPeers", null, ct);

    /// <summary>
    /// Mint a pairing invitation. Displays the PIN in the UI so the user
    /// can read it to the joiner.
    /// </summary>
    public Task<InvitationSnapshot> BeginInviteAsync(string displayName, CancellationToken ct = default) =>
        _rpc.CallAsync<InvitationSnapshot>("beginInvite", new { displayName }, ct);

    /// <summary>Cancel an outstanding invitation (PIN no longer valid).</summary>
    public Task CancelInviteAsync(string pin, CancellationToken ct = default) =>
        _rpc.CallAsync<bool>("cancelInvite", new { pin }, ct);

    /// <summary>
    /// Dial a remote otak-kvm instance, present <paramref name="pin"/>, and
    /// record each other's SPKI fingerprint on success.
    /// </summary>
    public Task<JoinResult> JoinPeerAsync(
        string host, int port, string pin, string displayName,
        CancellationToken ct = default) =>
        _rpc.CallAsync<JoinResult>("joinPeer",
            new { host, port, pin, displayName }, ct);

    /// <summary>Remove a paired peer from <c>peers.json</c>.</summary>
    public Task<bool> RemovePairedPeerAsync(string fingerprintHex, CancellationToken ct = default) =>
        _rpc.CallAsync<bool>("removePairedPeer", new { fingerprintHex }, ct);

    public ValueTask DisposeAsync() => _rpc.DisposeAsync();
}
