using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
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
/// Each client's encryption scheme (any <see cref="MwbCompat"/>)
/// is detected from its first bytes, so one listener serves all of them;
/// <see cref="LegacyPeerContext.Compat"/> only sets which scheme is tried
/// first. <see cref="LegacyPeer.Compat"/> reports what was detected.
///
/// On the IPv6 wildcard the listener is dual-mode, so IPv4 and IPv6
/// clients both reach it. Every inbound connection ends in exactly one of
/// 1034 InboundAccepted or 1033 InboundRejected (with its reason), unless
/// the server is stopping; an <see cref="InboundThrottle"/> admits clients
/// before any setup work and keeps rejection lines to one per source and
/// minute (#33).
/// </remarks>
public sealed class LegacyTcpServer : IAsyncDisposable
{
    /// <summary>
    /// How long a client that passed scheme detection may take to finish the
    /// handshake. MWB answers within a few hundred milliseconds; a client
    /// that stays silent is closed instead of holding a task and a socket
    /// until the service stops.
    /// </summary>
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(10);

    private readonly LegacyPeerContext _context;
    private readonly TcpListener _listener;
    private readonly TimeSpan? _detectTimeout;
    private readonly TimeSpan _handshakeTimeout;
    private readonly Channel<LegacyPeer> _peers;
    private readonly CancellationTokenSource _cts = new();
    private readonly ILogger _logger;
    private readonly InboundThrottle _throttle;
    private Task? _acceptLoop;

    /// <param name="detectTimeout">How long an accepted client may take to
    /// send enough bytes to identify its encryption scheme;
    /// <see cref="MwbSecureStreams.DefaultDetectTimeout"/> when null.</param>
    /// <param name="handshakeTimeout">How long a detected client may take to
    /// finish the handshake; <see cref="DefaultHandshakeTimeout"/> when null.</param>
    /// <param name="throttle">Admission and rejection-log limits; one with
    /// <see cref="InboundThrottleLimits.Default"/> when null.</param>
    public LegacyTcpServer(
        LegacyPeerContext context,
        IPEndPoint endpoint,
        ILogger? logger = null,
        TimeSpan? detectTimeout = null,
        TimeSpan? handshakeTimeout = null,
        InboundThrottle? throttle = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoint);

        _context = context;
        _detectTimeout = detectTimeout;
        _handshakeTimeout = handshakeTimeout ?? DefaultHandshakeTimeout;
        _listener = LegacyListener.Create(endpoint);
        // Every client handler writes its peer: many writers. DisposeAsync
        // reads too, to close the peers nobody took: two readers.
        _peers = Channel.CreateUnbounded<LegacyPeer>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
        });
        _logger = logger ?? NullLogger.Instance;
        _throttle = throttle ?? new InboundThrottle();
    }

    public IPEndPoint LocalEndPoint => (IPEndPoint)_listener.LocalEndpoint;

    /// <summary>
    /// Established inbound sessions. A peer read from here belongs to the
    /// reader, which disposes it; <see cref="DisposeAsync"/> closes every peer
    /// still queued, so a stopped server leaves no session open.
    /// </summary>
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
        var startedAt = Stopwatch.GetTimestamp();
        tcp.NoDelay = true;
        tcp.SendTimeout = 500;
        var remote = tcp.Client.RemoteEndPoint as IPEndPoint;
        var endpoint = EndpointText.Format(remote);
        var address = remote is null ? null : LegacyListener.ClientAddress(remote);

        if (_context.InboundIpValidator is not null
            && address is not null
            && !_context.InboundIpValidator(address))
        {
            LogRejected(LogLevel.Warning, address, endpoint, "SubnetPolicy", startedAt);
            tcp.Dispose();
            return;
        }

        InboundAdmission? admission = null;
        if (address is not null && !_throttle.TryAdmit(address, out admission, out var refusal))
        {
            LogRejected(LogLevel.Information, address, endpoint, refusal, startedAt);
            tcp.Dispose();
            return;
        }

        // Every path below ends the admission: Succeed after the handshake,
        // a failed setup otherwise.
        using var _ = admission;
        MwbSecureStreams streams;
        try
        {
            streams = await MwbSecureStreams.AcceptAsync(
                tcp.GetStream(),
                _context.SecurityCode,
                _context.Compat,
                LegacyHandshake.Channel,
                _detectTimeout,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (DetectionRejectReason(ex, ct) is { } reason)
        {
            // Wrong shared key, unsupported MWB version, silent or vanished
            // client: an expected outcome for a listening port.
            LogRejected(LogLevel.Information, address, endpoint, reason, startedAt);
            tcp.Dispose();
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug("Legacy server stopped while detecting {Endpoint}", endpoint);
            tcp.Dispose();
            return;
        }
        catch (Exception ex)
        {
            LogRejected(LogLevel.Warning, address, endpoint, "Error", startedAt, ex);
            tcp.Dispose();
            return;
        }

        LegacyPeer peer;
        try
        {
            var result = await HandshakeWithinDeadlineAsync(streams, ct).ConfigureAwait(false);
            if (result.Outcome != HandshakeOutcome.Ok)
            {
                if (ct.IsCancellationRequested)
                {
                    _logger.LogDebug("Legacy server stopped during the handshake with {Endpoint}", endpoint);
                }
                else
                {
                    // Cancelled without the service stopping means the deadline fired.
                    var reason = result.Outcome == HandshakeOutcome.Cancelled
                        ? "HandshakeTimeout"
                        : result.Outcome.ToString();
                    LogRejected(LogLevel.Information, address, endpoint, reason, startedAt);
                }

                await DisposeQuietlyAsync(streams).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            admission?.Succeed();
            peer = LegacyPeer.FromEstablishedConnection(
                tcp, streams, result.RemoteId, result.RemoteName ?? "mwb-peer", _context, _logger);
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException)
        {
            LogRejected(LogLevel.Information, address, endpoint, "ClosedDuringSetup", startedAt);
            await DisposeQuietlyAsync(streams).ConfigureAwait(false);
            tcp.Dispose();
            return;
        }
        catch (Exception ex) when (ex is InvalidDataException or AuthenticationTagMismatchException)
        {
            LogRejected(LogLevel.Information, address, endpoint, "Malformed", startedAt);
            await DisposeQuietlyAsync(streams).ConfigureAwait(false);
            tcp.Dispose();
            return;
        }
        catch (Exception ex)
        {
            LogRejected(LogLevel.Warning, address, endpoint, "Error", startedAt, ex);
            await DisposeQuietlyAsync(streams).ConfigureAwait(false);
            tcp.Dispose();
            return;
        }

        _logger.LogInformation(
            KvmLogEvents.InboundAccepted,
            "Accepted inbound legacy client {Endpoint} as {PeerId} {Name} ({Compat}) after {ElapsedMs} ms",
            endpoint, peer.Id, peer.DisplayName, streams.Compat, ElapsedMs(startedAt));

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

    /// <summary>
    /// The server handshake, bounded by <see cref="DefaultHandshakeTimeout"/>
    /// (or the configured value). A deadline or a stop shows up as
    /// <see cref="HandshakeOutcome.Cancelled"/>, whether it hit a read or a write.
    /// </summary>
    private async Task<HandshakeResult> HandshakeWithinDeadlineAsync(MwbSecureStreams streams, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_handshakeTimeout);
        try
        {
            return await LegacyHandshake.PerformAsync(
                streams, _context.SelfId, _context.SelfMachineName, PeerDirection.Inbound, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return new HandshakeResult(HandshakeOutcome.Cancelled, default, null, "cancelled");
        }
    }

    private static string? DetectionRejectReason(Exception ex, CancellationToken ct) => ex switch
    {
        TimeoutException when !ct.IsCancellationRequested => "DetectTimeout",
        AuthenticationTagMismatchException => "SecurityCodeMismatch",
        InvalidDataException => "UnknownScheme",
        EndOfStreamException or IOException => "ClosedDuringSetup",
        _ => null,
    };

    // One line per source and RejectLogInterval; NotLogged counts the
    // rejections of that source left out since its previous line.
    private void LogRejected(
        LogLevel level, IPAddress? address, string? endpoint, string reason, long startedAt, Exception? exception = null)
    {
        var notLogged = 0;
        if (address is not null && !_throttle.ShouldLogRejection(address, out notLogged))
        {
            return;
        }

        _logger.Log(
            level,
            KvmLogEvents.InboundRejected,
            exception,
            "Rejected inbound legacy client {Endpoint}: {Reason} after {ElapsedMs} ms ({NotLogged} not logged before)",
            endpoint, reason, ElapsedMs(startedAt), notLogged);
    }

    private static long ElapsedMs(long startedAt) =>
        (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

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

        // A handler that finishes from now on finds the writer complete and
        // closes its own peer. A peer already queued has no owner: left open it
        // keeps the client's session alive against a server that has stopped.
        _peers.Writer.TryComplete();
        while (_peers.Reader.TryRead(out var unread))
        {
            try
            {
                await unread.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // best effort: the socket is going away either way
            }
        }

        _cts.Dispose();
    }
}
