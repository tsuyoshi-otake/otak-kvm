using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;
using OtakKvm.Transport.Legacy.Clipboard;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Service;

/// <summary>
/// The <c>uploadFile</c> IPC method: push a file the App user dropped to a
/// peer over the MWB clipboard subconnection.
/// </summary>
/// <remarks>
/// The Service runs as LocalSystem and the pipe is open to the logged-on
/// user, so the method must not become a way to read what only SYSTEM can
/// read, or to send data anywhere on the network. Three rules:
/// <list type="bullet">
/// <item><description>the file is opened with the caller's rights
/// (<see cref="RpcCallContext.OpenReadAsClient"/>), so a file the caller
/// cannot read is refused;</description></item>
/// <item><description>the target must be a known peer: a live MWB connection,
/// a configured outbound peer, or an IP mapping. The check runs before the
/// file is opened;</description></item>
/// <item><description>at most <see cref="MaxFileBytes"/> bytes, the MWB
/// limit for a dropped file.</description></item>
/// </list>
/// </remarks>
internal sealed class FileUploadHandler
{
    /// <summary>MWB refuses to send a dropped file over 100 MB.</summary>
    public const long MaxFileBytes = LegacyClipboardHeader.MaxDataSize;

    /// <summary>100 MB at about 1.4 Mbit/s, as long as an otak-kvm peer waits.</summary>
    private static readonly TimeSpan TransferTimeout = LegacyClipboardLimits.Default.TransferTimeout;

    private readonly OtakKvmOptions _options;
    private readonly Func<IEnumerable<IPeer>> _livePeers;
    private readonly MachineId _selfId;
    private readonly string _selfName;
    private readonly ILogger _logger;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly UploadSender _send;

    /// <summary>Sends one file payload; the default dials the MWB clipboard port.</summary>
    public delegate Task UploadSender(
        LegacyClipboardRoute route, LegacyClipboardHeader header, byte[] payload, CancellationToken ct);

    /// <summary>A known peer.</summary>
    /// <param name="Configured">Its outbound entry, when it has one.</param>
    internal sealed record KnownTarget(IPAddress Address, LegacyOutboundPeer? Configured);

    public FileUploadHandler(
        OtakKvmOptions options,
        Func<IEnumerable<IPeer>> livePeers,
        MachineId selfId,
        string selfName,
        ILogger logger,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        UploadSender? send = null)
    {
        _options = options;
        _livePeers = livePeers;
        _selfId = selfId;
        _selfName = selfName;
        _logger = logger;
        _resolve = resolve ?? ResolveAsync;
        _send = send ?? SendOverClipboardChannelAsync;
    }

    /// <summary>
    /// Handles one request: true once the peer has taken the file, false when
    /// there is no security code for it (the App explains that case). Every
    /// other end throws, with a <see cref="FileUploadFailure"/> message.
    /// </summary>
    public async Task<bool> HandleAsync(JsonElement? p, RpcCallContext caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (p is null)
        {
            return false;
        }

        var host = p.Value.GetProperty("host").GetString();
        var path = p.Value.GetProperty("path").GetString();
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("uploadFile needs a host and a path.");
        }

        int? port = p.Value.TryGetProperty("port", out var portProp) ? portProp.GetInt32() : null;
        if (port is < 1 or > 65535)
        {
            throw new ArgumentException($"Port {port} is out of range.");
        }

        var target = await ResolveKnownTargetAsync(host.Trim(), ct).ConfigureAwait(false);
        if (FindRoute(target, port) is not { } route)
        {
            return false;
        }

        var bytes = await ReadAsCallerAsync(caller, path, ct).ConfigureAwait(false);
        var header = LegacyClipboardHeader.ForFile(bytes.Length, Path.GetFileName(path));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TransferTimeout);
        try
        {
            await _send(route, header, bytes, deadline.Token).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            throw new FileUploadException(FileUploadFailure.Unreachable, ex);
        }
        catch (Exception ex) when (ex is LegacyTransferNotReceivedException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new FileUploadException(FileUploadFailure.NotReceived, ex);
        }

        _logger.LogInformation("Uploaded {Bytes} bytes to {Endpoint}", bytes.Length, route.EndPoint);
        return true;
    }

    /// <summary>
    /// How to reach <paramref name="target"/>: as its live MWB connection
    /// does, else with the settings it would be dialled with. Null when there
    /// is no usable security code.
    /// </summary>
    private LegacyClipboardRoute? FindRoute(KnownTarget target, int? port)
    {
        var live = _livePeers().OfType<LegacyPeer>()
            .Select(peer => peer.ClipboardRoute)
            .FirstOrDefault(route => route is not null && Normalize(route.EndPoint.Address).Equals(target.Address));
        if (live is not null)
        {
            return port is { } asked ? live with { EndPoint = new IPEndPoint(target.Address, asked) } : live;
        }

        var code = SecurityCodeRules.IsUnset(target.Configured?.SecurityCode)
            ? _options.LegacySecurityCode
            : target.Configured.SecurityCode;
        return SecurityCodeRules.IsAcceptable(code)
            ? new LegacyClipboardRoute(
                new IPEndPoint(target.Address, port ?? _options.LegacyClipboardPort),
                new LegacyPeerLite(_selfId, _selfName, code, target.Configured?.Compat ?? _options.LegacyCompat))
            : null;
    }

    /// <summary>
    /// <paramref name="host"/> when it is a known peer; otherwise throws
    /// <see cref="FileUploadFailure.UnknownTarget"/>.
    /// </summary>
    internal async Task<KnownTarget> ResolveKnownTargetAsync(string host, CancellationToken ct)
    {
        IReadOnlyList<IPAddress> targets = await TryResolveAsync(host, ct).ConfigureAwait(false);

        // A name can have several addresses: the one that is connected counts.
        var live = _livePeers()
            .Select(peer => IPEndPoint.TryParse(peer.RemoteEndpoint ?? string.Empty, out var endpoint) ? Normalize(endpoint.Address) : null)
            .FirstOrDefault(address => address is not null && targets.Contains(address));
        if (live is not null)
        {
            targets = [live];
        }

        foreach (var entry in _options.OutboundLegacyPeers)
        {
            if (await FindAsync(entry.Host).ConfigureAwait(false) is { } address)
            {
                return new KnownTarget(address, entry);
            }
        }

        foreach (var name in _options.IpMappings.Values)
        {
            if (await FindAsync(name).ConfigureAwait(false) is { } address)
            {
                return new KnownTarget(address, null);
            }
        }

        return live is not null
            ? new KnownTarget(live, null)
            : throw new FileUploadException(FileUploadFailure.UnknownTarget);

        async Task<IPAddress?> FindAsync(string? name) =>
            string.IsNullOrWhiteSpace(name) || targets.Count == 0
                ? null
                : (await TryResolveAsync(name, ct).ConfigureAwait(false)).FirstOrDefault(targets.Contains);
    }

    // A name that does not resolve now matches nothing.
    private async Task<IPAddress[]> TryResolveAsync(string host, CancellationToken ct)
    {
        try
        {
            return [.. (await _resolve(host, ct).ConfigureAwait(false)).Select(Normalize)];
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>
    /// Reads the file through <paramref name="caller"/>, refusing more than
    /// <see cref="MaxFileBytes"/> before reading it all.
    /// </summary>
    /// <remarks>The error leaves out why the file cannot be read: that text
    /// holds the path, and the RPC server logs what a method throws.</remarks>
    internal static async Task<byte[]> ReadAsCallerAsync(RpcCallContext caller, string path, CancellationToken ct)
    {
        try
        {
            await using var stream = caller.OpenReadAsClient(path);
            if (stream.CanSeek && stream.Length > MaxFileBytes)
            {
                throw new FileUploadException(FileUploadFailure.TooLarge);
            }

            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxFileBytes)
                {
                    throw new FileUploadException(FileUploadFailure.TooLarge);
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FileUploadException(FileUploadFailure.Unreadable);
        }
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
        IPAddress.TryParse(host, out var ip)
            ? [ip]
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

    private Task SendOverClipboardChannelAsync(
        LegacyClipboardRoute route, LegacyClipboardHeader header, byte[] payload, CancellationToken ct) =>
        new LegacyClipboardChannelClient(route.Context, _logger).SendAsync(route.EndPoint, header, payload, ct);
}

/// <summary>A file that was not sent.</summary>
/// <param name="failure">One of <see cref="FileUploadFailure"/>.</param>
internal sealed class FileUploadException(string failure, Exception? inner = null) : Exception(failure, inner);
