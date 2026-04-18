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

    public ValueTask DisposeAsync() => _rpc.DisposeAsync();
}
