using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Server;

namespace OtakKvm.Transport.Legacy.Clipboard;

/// <summary>
/// Result of one clipboard transfer. Not a framework-wide type — only the
/// 15100 subconnection uses this.
/// </summary>
public sealed record LegacyClipboardTransfer(
    LegacyClipboardHeader Header,
    byte[] Payload,
    MachineId PeerId,
    string PeerName);

/// <summary>
/// Client side of the MWB port-15100 clipboard subconnection: dial, prime,
/// shake hand, write header, stream payload.
/// </summary>
public sealed class LegacyClipboardChannelClient
{
    private readonly LegacyPeerLite _context;
    private readonly ILogger _logger;

    public LegacyClipboardChannelClient(LegacyPeerLite context, ILogger? logger = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Dial <paramref name="endpoint"/> and push one payload.</summary>
    public async Task SendAsync(
        IPEndPoint endpoint,
        LegacyClipboardHeader header,
        ReadOnlyMemory<byte> payload,
        bool push = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(header);
        if (payload.Length != header.DataSize)
        {
            throw new ArgumentException(
                $"Payload length ({payload.Length}) must match header.DataSize ({header.DataSize}).",
                nameof(payload));
        }

        using var tcp = new TcpClient();
        tcp.NoDelay = true;
        await tcp.ConnectAsync(endpoint, ct).ConfigureAwait(false);

        // Disposal flushes the final zero-padded block, so the payload is
        // only complete on the wire once this scope ends without error.
        await using var streams = await MwbSecureStreams.OpenAsync(
            tcp.GetStream(), _context.SecurityCode, _context.Compat, ct).ConfigureAwait(false);
        var enc = streams.EncryptStream;

        var outgoing = LegacyClipboardHandshake.Build(_context.SelfId, _context.SelfName, push);
        var peer = await LegacyClipboardHandshake.ExchangeAsync(enc, streams.DecryptStream, outgoing, ct)
            .ConfigureAwait(false);
        _logger.LogDebug(
            "Clipboard channel handshook with {Peer} (src=0x{Src:X8})",
            peer.ReadMachineName(), peer.Src);

        var headerBytes = header.ToBytes();
        await enc.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (!payload.IsEmpty)
        {
            await enc.WriteAsync(payload, ct).ConfigureAwait(false);
        }

        await enc.FlushAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Server side of the MWB port-15100 clipboard subconnection. Accepts one
/// TCP connection, detects its encryption scheme, primes, shakes hand,
/// reads the header and <c>header.DataSize</c> raw bytes, then returns.
/// </summary>
/// <remarks>
/// Like <see cref="Server.LegacyTcpServer"/>, one listener serves Garage,
/// PowerToys and PowerToys 0.101+ senders; <see cref="LegacyPeerLite.Compat"/>
/// only sets which scheme is tried first.
/// </remarks>
public sealed class LegacyClipboardChannelServer : IAsyncDisposable
{
    private readonly LegacyPeerLite _context;
    private readonly TcpListener _listener;
    private readonly ILogger _logger;

    public LegacyClipboardChannelServer(
        LegacyPeerLite context, IPEndPoint endpoint, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _listener = LegacyListener.Create(endpoint);
        _logger = logger ?? NullLogger.Instance;
    }

    public IPEndPoint LocalEndPoint => (IPEndPoint)_listener.LocalEndpoint;

    public void Start() => _listener.Start();

    /// <summary>
    /// Accept one inbound clipboard transfer. Caller is responsible for
    /// deciding what to do with the assembled payload (system clipboard /
    /// file write / drop).
    /// </summary>
    public async Task<LegacyClipboardTransfer> AcceptOneAsync(CancellationToken ct = default)
    {
        using var tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        tcp.NoDelay = true;

        await using var streams = await MwbSecureStreams.AcceptAsync(
            tcp.GetStream(),
            _context.SecurityCode,
            _context.Compat,
            LegacyClipboardHandshake.IsHandshakePacketHead,
            ct: ct).ConfigureAwait(false);
        var dec = streams.DecryptStream;

        var outgoing = LegacyClipboardHandshake.Build(_context.SelfId, _context.SelfName);
        var peer = await LegacyClipboardHandshake.ExchangeAsync(streams.EncryptStream, dec, outgoing, ct)
            .ConfigureAwait(false);

        var headerBuf = new byte[LegacyClipboardHeader.WireSize];
        await ReadExactlyAsync(dec, headerBuf, ct).ConfigureAwait(false);
        var header = LegacyClipboardHeader.TryParse(headerBuf)
            ?? throw new InvalidDataException("Malformed clipboard header.");

        _logger.LogDebug(
            "Clipboard channel receiving {Bytes} from {Peer} (label='{Label}', {Compat})",
            header.DataSize, peer.ReadMachineName(), header.Label, streams.Compat);

        var payload = new byte[header.DataSize];
        if (header.DataSize > 0)
        {
            await ReadExactlyAsync(dec, payload, ct).ConfigureAwait(false);
        }

        return new LegacyClipboardTransfer(
            header, payload, new MachineId(peer.Src), peer.ReadMachineName());
    }

    public ValueTask DisposeAsync()
    {
        _listener.Stop();
        return ValueTask.CompletedTask;
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] destination, CancellationToken ct)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var n = await stream.ReadAsync(
                destination.AsMemory(total, destination.Length - total), ct).ConfigureAwait(false);
            if (n == 0)
            {
                throw new EndOfStreamException(
                    $"Peer closed with {total}/{destination.Length} bytes delivered.");
            }

            total += n;
        }
    }
}

/// <summary>
/// Minimal per-peer context for the clipboard subconnection. Separate from
/// <c>LegacyPeerContext</c> because the 15100 channel does not use a
/// clock / keep-alive / packet id counter.
/// </summary>
public sealed record LegacyPeerLite(
    MachineId SelfId,
    string SelfName,
    string SecurityCode,
    MwbCompat Compat = MwbCompat.Garage);
