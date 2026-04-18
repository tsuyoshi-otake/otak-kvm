#pragma warning disable CA2252   // System.Net.Quic is marked Preview in net10.0 RC

using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Transport.Native.Codec;
using OtakKvm.Transport.Native.Pairing;

namespace OtakKvm.Transport.Native.Quic;

/// <summary>
/// Accepts inbound QUIC connections, performs the native peer hello
/// exchange, and emits established <see cref="QuicPeer"/>s on the
/// <see cref="AcceptedPeers"/> channel.
/// </summary>
/// <remarks>
/// TLS validation is deliberately permissive at this stage of M5 — any
/// self-signed client cert is accepted. M5-next replaces this with SPKI
/// pinning against the <c>peers.json</c> store populated by the PIN
/// pairing flow.
/// </remarks>
public sealed class NativeQuicServer : IAsyncDisposable
{
    private readonly X509Certificate2 _serverCertificate;
    private readonly MachineId _selfId;
    private readonly string _selfName;
    private readonly ILogger _logger;
    private readonly Channel<QuicPeer> _peers;
    private readonly IPEndPoint _endpoint;
    private QuicListener? _listener;
    private Task? _acceptLoop;
    private CancellationTokenSource? _cts;

    private readonly PeerCertificateStore? _pinnedPeers;

    public NativeQuicServer(
        X509Certificate2 serverCertificate,
        MachineId selfId,
        string selfName,
        IPEndPoint? endpoint = null,
        ILogger? logger = null,
        PeerCertificateStore? pinnedPeers = null)
    {
        _serverCertificate = serverCertificate ?? throw new ArgumentNullException(nameof(serverCertificate));
        _selfId = selfId;
        _selfName = selfName ?? throw new ArgumentNullException(nameof(selfName));
        _endpoint = endpoint ?? new IPEndPoint(IPAddress.IPv6Any, NativeQuicConstants.DefaultListenerPort);
        _logger = logger ?? NullLogger.Instance;
        _pinnedPeers = pinnedPeers;
        _peers = Channel.CreateUnbounded<QuicPeer>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });
    }

    public ChannelReader<QuicPeer> AcceptedPeers => _peers.Reader;

    public IPEndPoint? LocalEndPoint => _listener?.LocalEndPoint;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (!QuicListener.IsSupported)
        {
            throw new PlatformNotSupportedException(
                "QUIC is not available on this host (missing libmsquic).");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var listenerOptions = new QuicListenerOptions
        {
            ListenEndPoint = _endpoint,
            ApplicationProtocols = NativeQuicConstants.AlpnProtocols(),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultStreamErrorCode = 0x0A,
                DefaultCloseErrorCode = 0x0B,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = _serverCertificate,
                    ApplicationProtocols = NativeQuicConstants.AlpnProtocols(),
                    ClientCertificateRequired = _pinnedPeers is not null,
                    RemoteCertificateValidationCallback = ValidateClientCertificate,
                },
            }),
        };

        _listener = await QuicListener.ListenAsync(listenerOptions, _cts.Token).ConfigureAwait(false);
        _acceptLoop = Task.Run(() => RunAcceptLoopAsync(_cts.Token));
    }

    private async Task RunAcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _listener is not null)
            {
                QuicConnection connection;
                try
                {
                    connection = await _listener.AcceptConnectionAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }

                _ = Task.Run(() => HandleConnectionAsync(connection, ct), CancellationToken.None);
            }
        }
        finally
        {
            _peers.Writer.TryComplete();
        }
    }

    private async Task HandleConnectionAsync(QuicConnection connection, CancellationToken ct)
    {
        try
        {
            var stream = await connection.AcceptInboundStreamAsync(ct).ConfigureAwait(false);

            // Peer hello exchange: server reads client's Hello then echoes
            // its own. Acts as the native analog of the MWB handshake.
            var peerHello = (await NativeEventCodec.DecodeAsync(stream, ct).ConfigureAwait(false))
                as PeerHelloEvent
                ?? throw new InvalidOperationException("First native envelope must be PeerHelloEvent.");

            var myHello = new PeerHelloEvent
            {
                Origin = _selfId,
                Target = peerHello.Origin,
                TimestampUnixNs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
                DisplayName = _selfName,
                Version = "otak-kvm/1",
            };
            await stream.WriteAsync(NativeEventCodec.Encode(myHello), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);

            var peer = QuicPeer.FromEstablishedConnection(
                connection, stream, peerHello.Origin, peerHello.DisplayName, _logger);
            await _peers.Writer.WriteAsync(peer, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Native QUIC inbound handler failed");
            try
            {
                await connection.CloseAsync(0x0B).ConfigureAwait(false);
            }
            catch { /* best-effort */ }
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private bool ValidateClientCertificate(
        object sender,
        System.Security.Cryptography.X509Certificates.X509Certificate? certificate,
        System.Security.Cryptography.X509Certificates.X509Chain? chain,
        System.Net.Security.SslPolicyErrors errors)
    {
        if (_pinnedPeers is null)
        {
            // Pre-pairing phase: anything goes. PeerHello origin is what
            // actually identifies the peer in this mode.
            return true;
        }

        if (certificate is not X509Certificate2 x)
        {
            _logger.LogWarning("Client presented no certificate; rejecting");
            return false;
        }

        var fingerprint = PeerCertificateStore.ComputeFingerprint(x);
        if (_pinnedPeers.Contains(fingerprint))
        {
            return true;
        }

        _logger.LogWarning(
            "Client SPKI fingerprint {Fingerprint} is not pinned; rejecting", fingerprint);
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null && !_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }

        if (_listener is not null)
        {
            try { await _listener.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        }

        _cts?.Dispose();
    }
}
