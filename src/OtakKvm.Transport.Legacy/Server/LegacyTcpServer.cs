using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Session;
using OtakKvm.Transport.Legacy.Wire;

namespace OtakKvm.Transport.Legacy.Server;

/// <summary>
/// TCP server that listens on the control port (default 15101), accepts
/// inbound MWB-compatible peers, runs the server-side handshake, and emits
/// established <see cref="LegacyPeer"/>s on the <see cref="AcceptedPeers"/>
/// channel.
/// </summary>
/// <remarks>
/// Each client's encryption scheme (Garage, PowerToys, PowerToys 0.101+)
/// is detected from its first bytes, so one listener serves all of them;
/// <see cref="LegacyPeerContext.Compat"/> only sets which scheme is tried
/// first. <see cref="LegacyPeer.Compat"/> reports what was detected.
/// </remarks>
public sealed class LegacyTcpServer : IAsyncDisposable
{
    public const int DefaultControlPort = 15101;
    public const int DefaultClipboardPort = 15100;

    private readonly LegacyPeerContext _context;
    private readonly TcpListener _listener;
    private readonly TimeSpan? _detectTimeout;
    private readonly Channel<LegacyPeer> _peers;
    private readonly CancellationTokenSource _cts = new();
    private readonly ILogger _logger;
    private Task? _acceptLoop;

    /// <param name="detectTimeout">How long an accepted client may take to
    /// send enough bytes to identify its encryption scheme;
    /// <see cref="MwbSecureStreams.DefaultDetectTimeout"/> when null.</param>
    public LegacyTcpServer(
        LegacyPeerContext context, IPEndPoint endpoint, ILogger? logger = null, TimeSpan? detectTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoint);

        _context = context;
        _detectTimeout = detectTimeout;
        _listener = new TcpListener(endpoint);
        _peers = Channel.CreateUnbounded<LegacyPeer>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });
        _logger = logger ?? NullLogger.Instance;
    }

    public IPEndPoint LocalEndPoint => (IPEndPoint)_listener.LocalEndpoint;

    public ChannelReader<LegacyPeer> AcceptedPeers => _peers.Reader;

    public void Start()
    {
        _listener.Start();
        _acceptLoop = Task.Run(() => RunAcceptLoopAsync(_cts.Token));
    }

    private async Task RunAcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient incoming;
                try
                {
                    incoming = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (SocketException ex)
                {
                    _logger.LogWarning(ex, "Legacy server accept failed");
                    continue;
                }

                _ = Task.Run(() => HandleClientAsync(incoming, ct), CancellationToken.None);
            }
        }
        finally
        {
            _peers.Writer.TryComplete();
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        tcp.NoDelay = true;
        tcp.SendTimeout = 500;

        if (_context.InboundIpValidator is not null
            && tcp.Client.RemoteEndPoint is System.Net.IPEndPoint remoteEp
            && !_context.InboundIpValidator(remoteEp.Address))
        {
            _logger.LogWarning(
                "Rejecting inbound legacy client {Endpoint} — failed IP validation (same-subnet policy)",
                remoteEp);
            tcp.Dispose();
            return;
        }

        MwbSecureStreams streams;
        try
        {
            streams = await MwbSecureStreams.AcceptAsync(
                tcp.GetStream(),
                _context.SecurityCode,
                _context.Compat,
                LegacyHandshake.IsHandshakeFrameHead,
                _detectTimeout,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or TimeoutException or EndOfStreamException or IOException)
        {
            // Wrong security code, unsupported MWB version, silent or
            // vanished client: an expected outcome for a listening port.
            _logger.LogInformation(
                "Rejected inbound legacy client {Endpoint}: {Reason}",
                tcp.Client.RemoteEndPoint, ex.Message);
            tcp.Dispose();
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Legacy server failed handling inbound client");
            tcp.Dispose();
            return;
        }

        _logger.LogDebug(
            "Inbound legacy client {Endpoint} speaks {Compat}",
            tcp.Client.RemoteEndPoint, streams.Compat);

        LegacyPeer peer;
        try
        {
            var result = await LegacyHandshake.PerformServerAsync(
                new LegacyFrameReader(streams.DecryptStream, streams.Magic),
                new LegacyFrameWriter(streams.EncryptStream, streams.Magic),
                _context.SelfId, _context.SelfMachineName, ct).ConfigureAwait(false);

            if (result.Outcome != HandshakeOutcome.Ok)
            {
                _logger.LogInformation(
                    "Inbound legacy handshake from {Endpoint} failed ({Outcome}): {Detail}",
                    tcp.Client.RemoteEndPoint, result.Outcome, result.ErrorDetail);
                await DisposeQuietlyAsync(streams).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            peer = LegacyPeer.FromEstablishedConnection(
                tcp, streams, result.RemoteId, result.RemoteName ?? "mwb-peer", _context, _logger);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Legacy server failed handling inbound client");
            await DisposeQuietlyAsync(streams).ConfigureAwait(false);
            tcp.Dispose();
            return;
        }

        // From here the peer owns the socket and streams.
        try
        {
            await _peers.Writer.WriteAsync(peer, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException)
        {
            _logger.LogDebug("Legacy server stopped before inbound peer {PeerId} was handed over", peer.Id);
            await peer.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Failure paths only: the handshake outcome is already logged, and the
    // final-block flush on a socket the client closed adds nothing.
    private static async Task DisposeQuietlyAsync(MwbSecureStreams streams)
    {
        try
        {
            await streams.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Security.Cryptography.CryptographicException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }

        _listener.Stop();

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch
            {
                // log-only path
            }
        }

        _cts.Dispose();
    }
}
