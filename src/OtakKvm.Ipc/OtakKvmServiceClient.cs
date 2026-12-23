using System.Text.Json;
using OtakKvm.Core;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.Ipc;

/// <summary>
/// Strongly-typed convenience wrapper around <see cref="NdjsonRpcClient"/>
/// for the App side. Exposes the methods that the tray UI needs without
/// forcing the caller to spell out JSON.
/// </summary>
public sealed class OtakKvmServiceClient : IAsyncDisposable
{
    /// <summary>
    /// Default upper bound for one request/response round trip. A Service
    /// that accepted the pipe but never answers would otherwise leave the
    /// caller (and any UI "busy" flag guarding it) waiting forever.
    /// </summary>
    public static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// <c>joinPeer</c> dials the remote PC and runs the pairing handshake
    /// inside the Service, so it gets a longer bound than ordinary calls.
    /// </summary>
    public static readonly TimeSpan JoinCallTimeout = TimeSpan.FromSeconds(60);

    private readonly NdjsonRpcClient _rpc;
    private readonly TimeSpan _callTimeout;

    private OtakKvmServiceClient(NdjsonRpcClient rpc, TimeSpan callTimeout)
    {
        _rpc = rpc;
        _callTimeout = callTimeout;
        _rpc.NotificationReceived += OnNotificationReceived;
    }

    /// <summary>
    /// Raised when the service pushes a hotkey action (e.g. Ctrl+Alt+M
    /// to show settings, Ctrl+Alt+Shift+Q to exit the App). The payload
    /// is the HotkeyAction enum name as a string.
    /// </summary>
    public event EventHandler<HotkeyFiredEventArgs>? HotkeyFired;

    /// <summary>
    /// Raised when the service pushes clipboard text received from a peer.
    /// The handler owns applying it to the user clipboard.
    /// </summary>
    public event EventHandler<ClipboardTextReceivedEventArgs>? ClipboardTextReceived;

    /// <summary>
    /// Raised when the service pushes a clipboard image received from a peer.
    /// The handler owns applying it to the user clipboard.
    /// </summary>
    public event EventHandler<ClipboardImageReceivedEventArgs>? ClipboardImageReceived;

    /// <summary>
    /// Raised when the service reports a connection status change (a link
    /// up or down, a new reason, a listener result); read the details with
    /// <see cref="GetStateAsync"/>.
    /// </summary>
    public event EventHandler? LinkChanged;

    private void OnNotificationReceived(object? sender, RpcNotificationEventArgs e)
    {
        if (e.Method == OtakKvmIpcConstants.LinkChangedNotification)
        {
            try
            {
                LinkChanged?.Invoke(this, EventArgs.Empty);
            }
            catch { }

            return;
        }

        if (e.Params is not { } p)
        {
            return;
        }

        if (e.Method == OtakKvmIpcConstants.ClipboardTextNotification)
        {
            try
            {
                if (p.TryGetProperty("text", out var textProp) && textProp.GetString() is { } text)
                {
                    ClipboardTextReceived?.Invoke(this, new ClipboardTextReceivedEventArgs(text));
                }
            }
            catch { }

            return;
        }

        if (e.Method == OtakKvmIpcConstants.ClipboardImageNotification)
        {
            try
            {
                if (p.TryGetProperty("png", out var pngProp) && pngProp.TryGetBytesFromBase64(out var png))
                {
                    ClipboardImageReceived?.Invoke(this, new ClipboardImageReceivedEventArgs(png));
                }
            }
            catch { }

            return;
        }

        if (e.Method != "hotkeyFired")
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

    /// <summary>
    /// Connect to the Service pipe.
    /// </summary>
    /// <param name="connectTimeout">How long to wait for the pipe; null waits until <paramref name="ct"/> fires.</param>
    /// <param name="ct">Cancels the connect attempt.</param>
    /// <param name="pipeName">Override for tests; defaults to <see cref="OtakKvmIpcConstants.PipeName"/>.</param>
    /// <param name="callTimeout">
    /// Upper bound for each later call on this client (default
    /// <see cref="DefaultCallTimeout"/>; <see cref="Timeout.InfiniteTimeSpan"/> disables it).
    /// A call that exceeds it throws <see cref="TimeoutException"/>. The
    /// Service answers one request per connection at a time, so after a
    /// timeout this client is no longer usable: dispose it and connect again.
    /// </param>
    /// <exception cref="ServiceUnavailableException">
    /// The pipe did not accept a connection within <paramref name="connectTimeout"/>.
    /// </exception>
    public static async Task<OtakKvmServiceClient> ConnectAsync(
        TimeSpan? connectTimeout = null,
        CancellationToken ct = default,
        string? pipeName = null,
        TimeSpan? callTimeout = null)
    {
        NdjsonRpcClient rpc;
        try
        {
            rpc = await NdjsonRpcClient.ConnectAsync(
                pipeName ?? OtakKvmIpcConstants.PipeName, connectTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ServiceUnavailableException(
                "The otak-kvm service pipe did not accept a connection in time.", ex);
        }

        return new OtakKvmServiceClient(rpc, callTimeout ?? DefaultCallTimeout);
    }

    /// <summary>
    /// One bounded round trip. Caller cancellation surfaces as
    /// <see cref="OperationCanceledException"/>; hitting the bound surfaces
    /// as <see cref="TimeoutException"/>.
    /// </summary>
    private async Task<TResult> CallAsync<TResult>(
        string method, object? parameters, CancellationToken ct, TimeSpan? timeout = null)
    {
        var limit = timeout ?? _callTimeout;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (limit != Timeout.InfiniteTimeSpan)
        {
            cts.CancelAfter(limit);
        }

        try
        {
            return await _rpc.CallAsync<TResult>(method, parameters, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"IPC call '{method}' did not complete within {limit.TotalSeconds:0.###} s.", ex);
        }
    }

    /// <summary>
    /// Send local clipboard text to every peer. Returns false when the
    /// service refused it (clipboard sharing off, or no peer connected) and,
    /// without asking the service, for a text over
    /// <see cref="OtakKvmIpcConstants.MaxClipboardTextChars"/>: it could pass
    /// the pipe's line limit, which would close this connection.
    /// </summary>
    public Task<bool> PublishClipboardTextAsync(string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Length > OtakKvmIpcConstants.MaxClipboardTextChars
            ? Task.FromResult(false)
            : CallAsync<bool>(OtakKvmIpcConstants.PublishClipboardTextMethod, new { text }, ct);
    }

    /// <summary>
    /// Send a local clipboard image (PNG) to every peer. Returns false when
    /// the service refused it and, without asking the service, for an image
    /// over <see cref="ClipboardPng.MaxBytes"/>, which would not fit in a line.
    /// </summary>
    public Task<bool> PublishClipboardImageAsync(byte[] png, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(png);
        return png.Length > ClipboardPng.MaxBytes
            ? Task.FromResult(false)
            : CallAsync<bool>(OtakKvmIpcConstants.PublishClipboardImageMethod, new { png }, ct);
    }

    /// <summary>Service health check. Returns "pong".</summary>
    public Task<string> PingAsync(CancellationToken ct = default) =>
        CallAsync<string>("ping", null, ct);

    /// <summary>The session agent's liveness answer (the launcher's check, #15).</summary>
    public Task<AgentHealthSnapshot> GetAgentHealthAsync(CancellationToken ct = default) =>
        CallAsync<AgentHealthSnapshot>(OtakKvmIpcConstants.GetAgentHealthMethod, null, ct);

    /// <summary>
    /// Full service snapshot: self id/name, listener endpoints, peers.
    /// </summary>
    public Task<ServiceStatusSnapshot> GetStateAsync(CancellationToken ct = default) =>
        CallAsync<ServiceStatusSnapshot>("getState", null, ct);

    /// <summary>List every paired peer in <c>peers.json</c>.</summary>
    public Task<IReadOnlyList<PairedPeerSnapshot>> ListPairedPeersAsync(CancellationToken ct = default) =>
        CallAsync<IReadOnlyList<PairedPeerSnapshot>>("listPairedPeers", null, ct);

    /// <summary>
    /// Mint a pairing invitation. Displays the PIN in the UI so the user
    /// can read it to the joiner.
    /// </summary>
    public Task<InvitationSnapshot> BeginInviteAsync(string displayName, CancellationToken ct = default) =>
        CallAsync<InvitationSnapshot>("beginInvite", new { displayName }, ct);

    /// <summary>Cancel an outstanding invitation (PIN no longer valid).</summary>
    public Task CancelInviteAsync(string pin, CancellationToken ct = default) =>
        CallAsync<bool>("cancelInvite", new { pin }, ct);

    /// <summary>
    /// Dial a remote otak-kvm instance, present <paramref name="pin"/>, and
    /// record each other's SPKI fingerprint on success.
    /// </summary>
    public Task<JoinResult> JoinPeerAsync(
        string host, int port, string pin, string displayName,
        CancellationToken ct = default) =>
        CallAsync<JoinResult>("joinPeer",
            new { host, port, pin, displayName }, ct, JoinCallTimeout);

    /// <summary>Remove a paired peer from <c>peers.json</c>.</summary>
    public Task<bool> RemovePairedPeerAsync(string fingerprintHex, CancellationToken ct = default) =>
        CallAsync<bool>("removePairedPeer", new { fingerprintHex }, ct);

    // ---- Profile management ----

    /// <summary>List all named profiles on disk.</summary>
    public Task<IReadOnlyList<ProfileSummary>> ListProfilesAsync(CancellationToken ct = default) =>
        CallAsync<IReadOnlyList<ProfileSummary>>("listProfiles", null, ct);

    /// <summary>Load a profile's full body (null if missing).</summary>
    public Task<ProfileBody?> GetProfileAsync(string name, CancellationToken ct = default) =>
        CallAsync<ProfileBody?>("getProfile", new { name }, ct);

    /// <summary>Create or replace a profile.</summary>
    public Task<bool> SaveProfileAsync(string name, ProfileBody body, CancellationToken ct = default) =>
        CallAsync<bool>("saveProfile", new { name, body }, ct);

    /// <summary>Delete a profile. Returns false if it didn't exist.</summary>
    public Task<bool> DeleteProfileAsync(string name, CancellationToken ct = default) =>
        CallAsync<bool>("deleteProfile", new { name }, ct);

    /// <summary>
    /// Mark a profile as active. Takes effect on the next Service restart.
    /// Pass null to clear the marker (fall back to appsettings.json only).
    /// </summary>
    public Task<bool> SetActiveProfileAsync(string? name, CancellationToken ct = default) =>
        CallAsync<bool>("setActiveProfile", new { name }, ct);

    /// <summary>
    /// Ask the Service to exit with a non-zero code so the SCM auto-restart
    /// policy (restart/5000/...) kicks in. For dev/foreground runs, the
    /// Service simply exits and must be relaunched manually.
    /// </summary>
    public Task<bool> RestartServiceAsync(CancellationToken ct = default) =>
        CallAsync<bool>("restartService", null, ct);

    /// <summary>
    /// Change the Easy Mouse mode (#48): <paramref name="mode"/> is an
    /// <c>EasyMouseMode</c> name (Enable, Ctrl, Shift or Disable). It applies
    /// to the next edge hit and is saved for the next start.
    /// </summary>
    /// <returns>False when an environment variable or the command line fixes
    /// the mode or the name is unknown; the mode stays as it was.</returns>
    public Task<bool> SetEasyMouseModeAsync(string mode, CancellationToken ct = default) =>
        CallAsync<bool>("setEasyMouseMode", new { mode }, ct);

    // ---- Matrix management ----

    /// <summary>Fetch the current machine matrix layout for the editor.</summary>
    public Task<MatrixSnapshot> GetMatrixAsync(CancellationToken ct = default) =>
        CallAsync<MatrixSnapshot>("getMatrix", null, ct);

    /// <summary>
    /// Replace the layout. Width/Height + Slots determine cell contents.
    /// Slots not present are treated as empty. Send the
    /// <see cref="MatrixSnapshot.Revision"/> of the layout the edit started
    /// from; see <see cref="MatrixSaveOutcome"/> for what can come back.
    /// </summary>
    public Task<MatrixSaveResult> SaveMatrixAsync(MatrixSnapshot layout, CancellationToken ct = default) =>
        CallAsync<MatrixSaveResult>("saveMatrix", new { layout }, ct);

    /// <summary>
    /// Ask the Service to push <paramref name="path"/> to the peer at
    /// <paramref name="host"/> over the MWB clipboard subconnection, on
    /// <paramref name="port"/> or the port that peer uses. An otak-kvm peer
    /// saves it into <c>Downloads\otak-kvm</c> of the user signed in there,
    /// MWB into <c>Desktop\MouseWithoutBorders</c>.
    /// </summary>
    /// <returns>True once the peer has taken the file; false when the Service
    /// has no security code for that peer.</returns>
    /// <exception cref="RpcException">Not sent; the message is one of
    /// <see cref="FileUploadFailure"/>.</exception>
    public Task<bool> UploadFileAsync(
        string host, string path, int? port = null,
        CancellationToken ct = default)
    {
        var args = port is { } p
            ? (object)new { host, port = p, path }
            : new { host, path };
        // The Service answers only after the whole file was sent, so the
        // duration depends on file size; the caller's token is the bound.
        return CallAsync<bool>("uploadFile", args, ct, Timeout.InfiniteTimeSpan);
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

public sealed class ClipboardTextReceivedEventArgs : EventArgs
{
    public ClipboardTextReceivedEventArgs(string text)
    {
        Text = text;
    }

    /// <summary>Clipboard text from a peer. Never log it.</summary>
    public string Text { get; }
}

public sealed class ClipboardImageReceivedEventArgs(byte[] png) : EventArgs
{
    /// <summary>Clipboard image from a peer, as PNG. Never log it.</summary>
    public byte[] Png { get; } = png;
}
