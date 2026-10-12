using System.Net;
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

    private readonly OtakKvmOptions _options;
    private readonly Func<IEnumerable<IPeer>> _livePeers;
    private readonly MachineId _selfId;
    private readonly string _selfName;
    private readonly ILogger _logger;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly UploadSender _send;

    /// <summary>Sends one file payload; the default dials the MWB clipboard port.</summary>
    public delegate Task UploadSender(
        IPEndPoint endpoint, LegacyClipboardHeader header, byte[] payload, LegacyPeerLite context, CancellationToken ct);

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
    /// Handles one request. False when no shared code is configured (the
    /// App explains that case); a refused target, an unreadable file or an
    /// oversized file throws, and the message reaches the App as the RPC
    /// error.
    /// </summary>
    public async Task<bool> HandleAsync(JsonElement? p, RpcCallContext caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (p is null || !SecurityCodeRules.IsAcceptable(_options.LegacySecurityCode))
        {
            return false;
        }

        var host = p.Value.GetProperty("host").GetString();
        var path = p.Value.GetProperty("path").GetString();
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("uploadFile needs a host and a path.");
        }

        var port = p.Value.TryGetProperty("port", out var portProp)
            ? portProp.GetInt32()
            : _options.LegacyClipboardPort;
        if (port is < 1 or > 65535)
        {
            throw new ArgumentException($"Port {port} is out of range.");
        }

        var address = await ResolveKnownTargetAsync(host.Trim(), ct).ConfigureAwait(false);
        var bytes = await ReadAsCallerAsync(caller, path, ct).ConfigureAwait(false);
        var name = Path.GetFileName(path);
        var header = LegacyClipboardHeader.ForFile(bytes.Length, name);
        var compat = LegacyCompatPlanner.ForUpload(
            _livePeers().OfType<LegacyPeer>().Select(peer => (peer.RemoteEndpoint, peer.Compat)),
            address,
            _options.LegacyCompat);
        var context = new LegacyPeerLite(_selfId, _selfName, _options.LegacySecurityCode!, compat);
        var endpoint = new IPEndPoint(address, port);

        await _send(endpoint, header, bytes, context, ct).ConfigureAwait(false);
        _logger.LogInformation("Uploaded {Bytes} bytes to {Endpoint}", bytes.Length, endpoint);
        return true;
    }

    /// <summary>
    /// The address of <paramref name="host"/> when it is a known peer;
    /// otherwise throws <see cref="UnauthorizedAccessException"/>.
    /// </summary>
    internal async Task<IPAddress> ResolveKnownTargetAsync(string host, CancellationToken ct)
    {
        var targets = (await _resolve(host, ct).ConfigureAwait(false)).Select(Normalize).ToArray();
        var known = new HashSet<IPAddress>();
        foreach (var peer in _livePeers())
        {
            if (IPEndPoint.TryParse(peer.RemoteEndpoint ?? string.Empty, out var endpoint))
            {
                known.Add(Normalize(endpoint.Address));
            }
        }

        var configured = _options.OutboundLegacyPeers.Select(e => e.Host)
            .Concat(_options.IpMappings.Values)
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var name in configured)
        {
            try
            {
                foreach (var address in await _resolve(name, ct).ConfigureAwait(false))
                {
                    known.Add(Normalize(address));
                }
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException)
            {
                // A configured name that does not resolve now cannot match.
            }
        }

        var match = targets.FirstOrDefault(known.Contains);
        return match ?? throw new UnauthorizedAccessException(
            $"'{host}' is not a connected or configured peer; files are only sent to known peers.");
    }

    /// <summary>
    /// Reads the file through <paramref name="caller"/>, refusing more than
    /// <see cref="MaxFileBytes"/> before reading it all.
    /// </summary>
    internal static async Task<byte[]> ReadAsCallerAsync(RpcCallContext caller, string path, CancellationToken ct)
    {
        await using var stream = caller.OpenReadAsClient(path);
        if (stream.CanSeek && stream.Length > MaxFileBytes)
        {
            throw new InvalidOperationException(
                $"The file is larger than {MaxFileBytes / (1024 * 1024)} MB and cannot be sent.");
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxFileBytes)
            {
                throw new InvalidOperationException(
                    $"The file is larger than {MaxFileBytes / (1024 * 1024)} MB and cannot be sent.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
        IPAddress.TryParse(host, out var ip)
            ? [ip]
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

    private Task SendOverClipboardChannelAsync(
        IPEndPoint endpoint, LegacyClipboardHeader header, byte[] payload, LegacyPeerLite context, CancellationToken ct) =>
        new LegacyClipboardChannelClient(context, _logger).SendAsync(endpoint, header, payload, push: false, ct);
}
