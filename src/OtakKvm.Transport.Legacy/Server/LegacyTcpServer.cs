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
public sealed class LegacyTcpServer : IAsyncDisposable
{
    public const int DefaultControlPort = 15101;
    public const int DefaultClipboardPort = 15100;

    private readonly LegacyPeerContext _context;
    private readonly TcpListener _listener;
    private readonly Channel<LegacyPeer> _peers;
    private readonly CancellationTokenSource _cts = new();
    private readonly ILogger _logger;
    private Task? _acceptLoop;

    public LegacyTcpServer(LegacyPeerContext context, IPEndPoint endpoint, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoint);

        _context = context;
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

        var cipher = MwbCipher.FromSecurityCode(_context.SecurityCode, _context.Compat);
        var magic = MwbMagicNumber.Compute(_context.SecurityCode, _context.Compat);
        var network = tcp.GetStream();
        var encStream = cipher.CreateEncryptingStream(network);
        var decStream = cipher.CreateDecryptingStream(network);

        try
        {
            await MwbIvPriming.PrimeAsync(encStream, decStream, ct).ConfigureAwait(false);
            var reader = new LegacyFrameReader(decStream, magic);
            var writer = new LegacyFrameWriter(encStream, magic);

            var result = await LegacyHandshake.PerformServerAsync(
                reader, writer, _context.SelfId, _context.SelfMachineName, ct).ConfigureAwait(false);

            if (result.Outcome != HandshakeOutcome.Ok)
            {
                _logger.LogInformation(
                    "Inbound legacy handshake from {Endpoint} failed ({Outcome}): {Detail}",
                    tcp.Client.RemoteEndPoint, result.Outcome, result.ErrorDetail);
                await encStream.DisposeAsync().ConfigureAwait(false);
                await decStream.DisposeAsync().ConfigureAwait(false);
                cipher.Dispose();
                tcp.Dispose();
                return;
            }

            var peer = LegacyPeer.FromEstablishedConnection(
                tcp, cipher, encStream, decStream, magic,
                result.RemoteId, result.RemoteName ?? "mwb-peer", _context, _logger);
            await _peers.Writer.WriteAsync(peer, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Legacy server failed handling inbound client");
            cipher.Dispose();
            tcp.Dispose();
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
