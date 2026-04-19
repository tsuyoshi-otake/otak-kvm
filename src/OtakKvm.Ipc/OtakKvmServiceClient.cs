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
        _rpc.NotificationReceived += OnNotificationReceived;
    }

    /// <summary>
    /// Raised when the service pushes a hotkey action (e.g. Ctrl+Alt+M
    /// to show settings, Ctrl+Alt+Shift+Q to exit the App). The payload
    /// is the HotkeyAction enum name as a string.
    /// </summary>
    public event EventHandler<HotkeyFiredEventArgs>? HotkeyFired;

    private void OnNotificationReceived(object? sender, RpcNotificationEventArgs e)
    {
        if (e.Method != "hotkeyFired" || e.Params is not { } p)
        {
            return;
        }

        try
        {
            if (p.TryGetProperty("action", out var act) && act.GetString() is { } action)
            {
                HotkeyFired?.Invoke(this, new HotkeyFiredEventArgs(action));
            }
        }
        catch { }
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

    // ---- Profile management ----

    /// <summary>List all named profiles on disk.</summary>
    public Task<IReadOnlyList<ProfileSummary>> ListProfilesAsync(CancellationToken ct = default) =>
        _rpc.CallAsync<IReadOnlyList<ProfileSummary>>("listProfiles", null, ct);

    /// <summary>Load a profile's full body (null if missing).</summary>
    public Task<ProfileBody?> GetProfileAsync(string name, CancellationToken ct = default) =>
        _rpc.CallAsync<ProfileBody?>("getProfile", new { name }, ct);

    /// <summary>Create or replace a profile.</summary>
    public Task<bool> SaveProfileAsync(string name, ProfileBody body, CancellationToken ct = default) =>
        _rpc.CallAsync<bool>("saveProfile", new { name, body }, ct);

    /// <summary>Delete a profile. Returns false if it didn't exist.</summary>
    public Task<bool> DeleteProfileAsync(string name, CancellationToken ct = default) =>
        _rpc.CallAsync<bool>("deleteProfile", new { name }, ct);

    /// <summary>
    /// Mark a profile as active. Takes effect on the next Service restart.
    /// Pass null to clear the marker (fall back to appsettings.json only).
    /// </summary>
    public Task<bool> SetActiveProfileAsync(string? name, CancellationToken ct = default) =>
        _rpc.CallAsync<bool>("setActiveProfile", new { name }, ct);

    /// <summary>
    /// Ask the Service to exit with a non-zero code so the SCM auto-restart
    /// policy (restart/5000/...) kicks in. For dev/foreground runs, the
    /// Service simply exits and must be relaunched manually.
    /// </summary>
    public Task<bool> RestartServiceAsync(CancellationToken ct = default) =>
        _rpc.CallAsync<bool>("restartService", null, ct);

    // ---- Matrix management ----

    /// <summary>Fetch the current machine matrix layout for the editor.</summary>
    public Task<MatrixSnapshot> GetMatrixAsync(CancellationToken ct = default) =>
        _rpc.CallAsync<MatrixSnapshot>("getMatrix", null, ct);

    /// <summary>
    /// Replace the layout. Width/Height + Slots determine cell contents.
    /// Slots not present are treated as empty.
    /// </summary>
    public Task<bool> SaveMatrixAsync(MatrixSnapshot layout, CancellationToken ct = default) =>
        _rpc.CallAsync<bool>("saveMatrix", new { layout }, ct);

    /// <summary>
    /// Force a focus switch to <paramref name="machineId"/>. 0 = self.
    /// </summary>
    public Task<bool> SwitchActiveMachineAsync(uint machineId, CancellationToken ct = default) =>
        _rpc.CallAsync<bool>("switchActiveMachine", new { machineId }, ct);

    /// <summary>
    /// Ask the Service to push <paramref name="path"/> to the peer at
    /// <paramref name="host"/>:<paramref name="port"/> (default 15100) over
    /// the MWB clipboard subconnection with label <c>file:{name}</c>.
    /// Receiver writes it under %USERPROFILE%\Downloads\otak-kvm\.
    /// </summary>
    public Task<bool> UploadFileAsync(
        string host, string path, int? port = null,
        CancellationToken ct = default)
    {
        var args = port is { } p
            ? (object)new { host, port = p, path }
            : new { host, path };
        return _rpc.CallAsync<bool>("uploadFile", args, ct);
    }

    public ValueTask DisposeAsync()
    {
        _rpc.NotificationReceived -= OnNotificationReceived;
        return _rpc.DisposeAsync();
    }
}

public sealed class HotkeyFiredEventArgs : EventArgs
{
    public HotkeyFiredEventArgs(string action)
    {
        Action = action;
    }

    public string Action { get; }
}
