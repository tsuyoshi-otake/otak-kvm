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
    /// <summary>
    /// How long the inviter keeps a pairing connection open after answering,
    /// waiting for the joiner to read the answer and close the connection.
    /// </summary>
    private static readonly TimeSpan PairingCloseGrace = TimeSpan.FromSeconds(5);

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
    private readonly PairingService? _pairing;
    private readonly Func<IPAddress, bool>? _inboundValidator;

    public NativeQuicServer(
        X509Certificate2 serverCertificate,
        MachineId selfId,
        string selfName,
        IPEndPoint? endpoint = null,
        ILogger? logger = null,
        PeerCertificateStore? pinnedPeers = null,
        PairingService? pairing = null,
        Func<IPAddress, bool>? inboundValidator = null)
    {
        _serverCertificate = serverCertificate ?? throw new ArgumentNullException(nameof(serverCertificate));
        _selfId = selfId;
        _selfName = selfName ?? throw new ArgumentNullException(nameof(selfName));
        _endpoint = endpoint ?? new IPEndPoint(IPAddress.IPv6Any, NativeQuicConstants.DefaultListenerPort);
        _logger = logger ?? NullLogger.Instance;
        _pinnedPeers = pinnedPeers;
        _pairing = pairing;
        _inboundValidator = inboundValidator;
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
            if (_inboundValidator is not null
                && connection.RemoteEndPoint is IPEndPoint remoteEp
                && !_inboundValidator(remoteEp.Address))
            {
                _logger.LogWarning(
                    "Rejecting native QUIC inbound from {Remote}: subnet policy",
                    remoteEp.Address);
                try { await connection.CloseAsync(0x0B).ConfigureAwait(false); }
                catch { }
                await connection.DisposeAsync().ConfigureAwait(false);
                return;
            }

            var stream = await connection.AcceptInboundStreamAsync(ct).ConfigureAwait(false);

            // First envelope decides the connection mode: a PairingRequest
            // means the client is trying to be added to our peers.json via
            // a PIN we minted earlier; a PeerHello means "I am already
            // paired — please set me up as a normal peer".
            var firstEnvelope = await NativeEventCodec.DecodeAsync(stream, ct).ConfigureAwait(false);

            switch (firstEnvelope)
            {
                case PairingRequestEvent req:
                    await HandlePairingAsync(connection, stream, req, ct).ConfigureAwait(false);
                    return;

                case PeerHelloEvent peerHello:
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
                        connection, stream, peerHello.Origin, peerHello.DisplayName, _logger, PeerDirection.Inbound);
                    await _peers.Writer.WriteAsync(peer, ct).ConfigureAwait(false);
                    return;

                default:
                    throw new InvalidOperationException(
                        $"First native envelope must be PairingRequestEvent or PeerHelloEvent; got {firstEnvelope?.GetType().Name ?? "(null)"}.");
            }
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

    private async Task HandlePairingAsync(
        QuicConnection connection,
        QuicStream stream,
        PairingRequestEvent request,
        CancellationToken ct)
    {
        string reason = "pairing is not enabled on this host";
        bool accepted = false;

        if (_pairing is not null && _pinnedPeers is not null)
        {
            if (_pairing.TryConsume(request.Pin, out var invitation))
            {
                // TLS gave us the client's cert. Persist its SPKI.
                var clientCert = connection.RemoteCertificate as X509Certificate2;
                if (clientCert is null)
                {
                    reason = "no client certificate presented";
                }
                else
                {
                    var fingerprint = PeerCertificateStore.ComputeFingerprint(clientCert);
                    _pinnedPeers.Upsert(new PairedPeer(
                        Id: request.Origin.Value,
                        Name: request.DisplayName,
                        FingerprintHex: fingerprint,
                        PairedAtUnixSeconds: DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                    await _pinnedPeers.SaveAsync(ct).ConfigureAwait(false);
                    accepted = true;
                    reason = $"paired (invitation created {invitation!.CreatedAtUtc:u})";
                    _logger.LogInformation(
                        "Paired new native peer {Id} '{Name}' fp={Fingerprint}",
                        request.Origin, request.DisplayName, fingerprint);
                }
            }
            else
            {
                reason = "PIN is unknown or expired";
            }
        }

        var response = new PairingResponseEvent
        {
            Origin = _selfId,
            Target = request.Origin,
            TimestampUnixNs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
            Accepted = accepted,
            DisplayName = _selfName,
            Reason = reason,
        };
        await stream.WriteAsync(NativeEventCodec.Encode(response), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        // CloseAsync is an immediate close: the joiner's read fails with
        // "Connection aborted by peer" even for an answer that was already
        // sent, leaving it unpaired while this side has consumed the PIN and
        // pinned its certificate. The joiner closes the connection once it
        // has read the answer (its read side ending is that signal, as it
        // never finishes its write side), so wait for that, bounded by
        // PairingCloseGrace and by server shutdown, then close either way.
        try
        {
            await stream.ReadsClosed.WaitAsync(PairingCloseGrace, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is QuicException or TimeoutException or OperationCanceledException)
        {
            // QuicException: the joiner closed the connection (the normal end).
        }

        // The joiner will reconnect in pinning mode.
        try
        {
            await connection.CloseAsync(0x00).ConfigureAwait(false);
        }
        catch { /* best-effort */ }
        await connection.DisposeAsync().ConfigureAwait(false);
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

        // Pairing window: while at least one active invitation exists, we
        // temporarily accept unknown certs so the joiner can reach the
        // pairing handler. The PairingRequestEvent's PIN then decides.
        if (_pairing is not null && _pairing.HasActiveInvitations)
        {
            _logger.LogInformation(
                "Client fp={Fingerprint} not pinned but pairing invitation is open; allowing handshake",
                fingerprint);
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
