#pragma warning disable CA2252   // System.Net.Quic is marked Preview in net10.0 RC

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Native.Codec;
using OtakKvm.Transport.Native.Pairing;

namespace OtakKvm.Transport.Native.Quic;

/// <summary>
/// Accepts inbound QUIC connections, performs the native peer hello
/// exchange, and emits established <see cref="QuicPeer"/>s on the
/// <see cref="AcceptedPeers"/> channel.
/// </summary>
/// <remarks>
/// <para>Without a <see cref="PeerCertificateStore"/> any self-signed client
/// certificate is accepted. With one, only pinned SPKIs complete the TLS
/// handshake, except that an open pairing invitation with attempts left lets
/// any certificate reach the pairing handler; a hello is answered only from
/// a pinned certificate and only when it names the machine that certificate
/// was paired as, and the session ends when that pin is removed (#27).</para>
/// <para>Pairing is a SPAKE2 run over the invitation code (#28): each request
/// that reaches the handler costs the invitation one of its
/// <see cref="PairingService.MaxAttempts"/> attempts, the code never crosses
/// the wire, and the joiner's certificate is pinned only after its key
/// confirmation matched. Each pairing logs 1038 NativePairing.</para>
/// <para>What a client can hold before it is a session is bounded (#30):
/// the same-subnet policy refuses it before this host presents its
/// certificate, its first frame must arrive within
/// <see cref="NativeQuicServerLimits.HandshakeTimeout"/> and fit in
/// <see cref="NativeQuicConstants.MaxHandshakeFrameBytes"/>, and at most
/// <see cref="NativeQuicServerLimits.MaxPendingHandshakes"/> accepted
/// connections wait for it. A failed handshake never stops the accept
/// loop. Each refusal logs 1036 NativeInboundRejected, once per reason and
/// minute.</para>
/// </remarks>
public sealed class NativeQuicServer : IAsyncDisposable
{
    /// <summary>
    /// How long the inviter keeps a pairing connection open after answering,
    /// waiting for the joiner to read the answer and close the connection.
    /// </summary>
    private static readonly TimeSpan PairingCloseGrace = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan RejectLogInterval = TimeSpan.FromSeconds(60);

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
    private readonly NativeQuicServerLimits _limits;
    private readonly NativeQuicLiveness _liveness;
    private readonly LogRateLimiter<string> _rejectLog = new(RejectLogInterval);

    // Only for accept failures that are not a client's failed handshake, so
    // an error that repeats does not spin the loop.
    private readonly ExponentialBackoff _acceptErrorBackoff = new(
        TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(2));

    private int _pendingHandshakes;

    public NativeQuicServer(
        X509Certificate2 serverCertificate,
        MachineId selfId,
        string selfName,
        IPEndPoint? endpoint = null,
        ILogger? logger = null,
        PeerCertificateStore? pinnedPeers = null,
        PairingService? pairing = null,
        Func<IPAddress, bool>? inboundValidator = null,
        NativeQuicServerLimits? limits = null,
        NativeQuicLiveness? liveness = null)
    {
        _serverCertificate = serverCertificate ?? throw new ArgumentNullException(nameof(serverCertificate));
        _selfId = selfId;
        _selfName = selfName ?? throw new ArgumentNullException(nameof(selfName));
        _endpoint = endpoint ?? new IPEndPoint(IPAddress.IPv6Any, NativeQuicConstants.DefaultListenerPort);
        _logger = logger ?? NullLogger.Instance;
        _pinnedPeers = pinnedPeers;
        _pairing = pairing;
        _inboundValidator = inboundValidator;
        _limits = limits ?? NativeQuicServerLimits.Default;
        _liveness = NativeQuicLiveness.Resolve(liveness);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_limits.HandshakeTimeout, TimeSpan.Zero, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.MaxPendingHandshakes, 1, nameof(limits));

        // Every connection handler writes its peer: many writers. DisposeAsync
        // reads too, to close the peers nobody took: two readers.
        _peers = Channel.CreateUnbounded<QuicPeer>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
        });
    }

    /// <summary>
    /// Established inbound sessions. A peer read from here belongs to the
    /// reader, which disposes it; <see cref="DisposeAsync"/> closes every peer
    /// still queued, so a stopped server leaves no session open.
    /// </summary>
    public ChannelReader<QuicPeer> AcceptedPeers => _peers.Reader;

    public IPEndPoint? LocalEndPoint => _listener?.LocalEndPoint;

    /// <summary>Accepted connections that have not become a session or been closed yet.</summary>
    internal int PendingHandshakes => Volatile.Read(ref _pendingHandshakes);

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
            ConnectionOptionsCallback = (connection, _, _) =>
            {
                // Runs on the client's first packet, before this host sends
                // its certificate: a refused client gets nothing (the
                // listener disposes the connection and AcceptConnectionAsync
                // reports the exception).
                if (_inboundValidator is not null && !_inboundValidator(connection.RemoteEndPoint.Address))
                {
                    throw new InboundRefusedException(connection.RemoteEndPoint);
                }

                var options = new QuicServerConnectionOptions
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
                };
                _liveness.ApplyTo(options);
                return ValueTask.FromResult(options);
            },
        };

        var listener = await QuicListener.ListenAsync(listenerOptions, _cts.Token).ConfigureAwait(false);
        _listener = listener;
        var token = _cts.Token;
        _acceptLoop = Task.Run(() => RunAcceptLoopAsync(listener, token));
    }

    private async Task RunAcceptLoopAsync(QuicListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                QuicConnection connection;
                try
                {
                    connection = await listener.AcceptConnectionAsync(ct).ConfigureAwait(false);
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is ObjectDisposedException or ChannelClosedException)
                {
                    return;   // the listener is gone
                }
                catch (Exception ex)
                {
                    // One client's failed handshake: refuse it, keep listening.
                    if (!await OnAcceptFailedAsync(ex, ct).ConfigureAwait(false))
                    {
                        return;
                    }

                    continue;
                }

                _acceptErrorBackoff.Reset();
                if (Interlocked.Increment(ref _pendingHandshakes) > _limits.MaxPendingHandshakes)
                {
                    Interlocked.Decrement(ref _pendingHandshakes);
                    LogRejected(LogLevel.Information, connection.RemoteEndPoint, RejectReason.ServerBusy);
                    _ = CloseQuietlyAsync(connection, stream: null);
                    continue;
                }

                _ = Task.Run(() => HandleConnectionAsync(connection, ct), CancellationToken.None);
            }
        }
        finally
        {
            _peers.Writer.TryComplete();
        }
    }

    /// <summary>
    /// The Reason an accept failure is logged with: SubnetPolicy, HandshakeFailed
    /// (a client's failed QUIC or TLS handshake, routine) or Error (anything
    /// else; the loop backs off before the next accept).
    /// </summary>
    internal static string ClassifyAcceptFailure(Exception ex) => ex switch
    {
        QuicException { InnerException: InboundRefusedException } => RejectReason.SubnetPolicy,
        QuicException or AuthenticationException => RejectReason.HandshakeFailed,
        _ => RejectReason.Error,
    };

    /// <returns>False when the server is shutting down.</returns>
    private async Task<bool> OnAcceptFailedAsync(Exception ex, CancellationToken ct)
    {
        switch (ClassifyAcceptFailure(ex))
        {
            case RejectReason.SubnetPolicy when ex.InnerException is InboundRefusedException refused:
                LogRejected(LogLevel.Warning, refused.Remote, RejectReason.SubnetPolicy);
                return true;

            case RejectReason.HandshakeFailed:
                LogHandshakeFailed(LogLevel.Information, RejectReason.HandshakeFailed, ex, exception: null);
                return true;
        }

        LogHandshakeFailed(LogLevel.Warning, RejectReason.Error, ex, ex);
        try
        {
            await Task.Delay(_acceptErrorBackoff.NextDelay(), ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    // Owns the connection until it becomes a QuicPeer; holds one pending
    // handshake slot until then.
    private async Task HandleConnectionAsync(QuicConnection connection, CancellationToken ct)
    {
        var acceptedAt = Stopwatch.GetTimestamp();
        var remote = connection.RemoteEndPoint;
        QuicStream? stream = null;
        var handedOver = false;
        try
        {
            // The first envelope decides the connection mode: a
            // PairingRequest means the client is trying to be added to our
            // peers.json with an invitation we opened earlier; a PeerHello
            // means "I am already paired, please set me up as a normal peer".
            InputEvent? firstEnvelope;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                deadline.CancelAfter(_limits.HandshakeTimeout);
                try
                {
                    stream = await connection.AcceptInboundStreamAsync(deadline.Token).ConfigureAwait(false);
                    firstEnvelope = await NativeEventCodec.DecodeAsync(
                        stream, NativeQuicConstants.MaxHandshakeFrameBytes, onUnknownType: null, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    LogRejected(LogLevel.Information, remote, RejectReason.HandshakeTimeout, acceptedAt);
                    return;
                }
            }

            switch (firstEnvelope)
            {
                case PairingRequestEvent req:
                    await HandlePairingAsync(connection, stream, req, ct).ConfigureAwait(false);
                    return;

                case PeerHelloEvent peerHello:
                    if (!TryAuthorizeHello(connection, peerHello, out var unpinned, out var refusal))
                    {
                        LogRejected(LogLevel.Warning, remote, refusal, acceptedAt);
                        return;
                    }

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
                        connection, stream, peerHello.Origin, peerHello.DisplayName, _logger, PeerDirection.Inbound, unpinned);
                    handedOver = true;
                    if (!_peers.Writer.TryWrite(peer))
                    {
                        await peer.DisposeAsync().ConfigureAwait(false);   // the server is shutting down
                    }

                    return;

                case null:
                    LogRejected(LogLevel.Information, remote, RejectReason.ClosedDuringSetup, acceptedAt);
                    return;

                default:
                    LogRejected(LogLevel.Information, remote, RejectReason.InvalidHello, acceptedAt);
                    return;
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The server is shutting down.
        }
        catch (Exception ex)
        {
            switch (ex)
            {
                case InvalidDataException or NotSupportedException or JsonException:
                    LogRejected(LogLevel.Information, remote, RejectReason.InvalidHello, acceptedAt);
                    break;
                case QuicException or EndOfStreamException or IOException:
                    LogRejected(LogLevel.Information, remote, RejectReason.ClosedDuringSetup, acceptedAt);
                    break;
                default:
                    LogRejected(LogLevel.Warning, remote, RejectReason.Error, acceptedAt, ex);
                    break;
            }
        }
        finally
        {
            if (!handedOver)
            {
                await CloseQuietlyAsync(connection, stream).ConfigureAwait(false);
            }

            Interlocked.Decrement(ref _pendingHandshakes);
        }
    }

    // With a store, a hello must come from a pinned certificate (an open
    // invitation only lets an unknown one reach the pairing handler) and
    // name the machine that certificate was paired as (#27).
    private bool TryAuthorizeHello(
        QuicConnection connection,
        PeerHelloEvent hello,
        out CancellationToken unpinned,
        [NotNullWhen(false)] out string? refusal)
    {
        unpinned = CancellationToken.None;
        refusal = null;
        if (_pinnedPeers is null)
        {
            return true;
        }

        if (connection.RemoteCertificate is not X509Certificate2 certificate
            || !_pinnedPeers.TryGetPinned(PeerCertificateStore.ComputeFingerprint(certificate), out var paired, out unpinned))
        {
            refusal = RejectReason.NotPaired;
            return false;
        }

        if (paired.Id != hello.Origin.Value)
        {
            unpinned = CancellationToken.None;
            refusal = RejectReason.IdentityMismatch;
            return false;
        }

        return true;
    }

    private static async Task CloseQuietlyAsync(QuicConnection connection, QuicStream? stream)
    {
        try
        {
            await connection.CloseAsync(0x0B).ConfigureAwait(false);
        }
        catch { /* best-effort: already closed or disposed */ }

        if (stream is not null)
        {
            try { await stream.DisposeAsync().ConfigureAwait(false); } catch { /* best-effort */ }
        }

        try { await connection.DisposeAsync().ConfigureAwait(false); } catch { /* best-effort */ }
    }

    // One line per Reason and RejectLogInterval; NotLogged counts the
    // rejections of that Reason left out since its previous line.
    private void LogRejected(
        LogLevel level, IPEndPoint? remote, string reason, long? acceptedAt = null, Exception? exception = null)
    {
        var gate = _rejectLog.Check(reason);
        if (!gate.Emit)
        {
            return;
        }

        if (acceptedAt is { } startedAt)
        {
            _logger.Log(
                level,
                KvmLogEvents.NativeInboundRejected,
                exception,
                "Rejected inbound native client {Endpoint}: {Reason} after {ElapsedMs} ms ({NotLogged} not logged before)",
                EndpointText.Format(remote), reason, (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, gate.Suppressed);
        }
        else
        {
            _logger.Log(
                level,
                KvmLogEvents.NativeInboundRejected,
                "Rejected inbound native client {Endpoint}: {Reason} ({NotLogged} not logged before)",
                EndpointText.Format(remote), reason, gate.Suppressed);
        }
    }

    // The listener reports a failed handshake without the client's address.
    private void LogHandshakeFailed(LogLevel level, string reason, Exception failure, Exception? exception)
    {
        var gate = _rejectLog.Check(reason);
        if (!gate.Emit)
        {
            return;
        }

        var error = failure is QuicException quic ? $"Quic{quic.QuicError}" : failure.GetType().Name;
        _logger.Log(
            level,
            KvmLogEvents.NativeInboundRejected,
            exception,
            "Rejected inbound native client: {Reason} ({Error}) ({NotLogged} not logged before)",
            reason, error, gate.Suppressed);
    }

    // Reasons of 1038 NativePairing lines; a refusal is rate-limited like a
    // 1036 rejection, under its own key.
    private static class PairingLog
    {
        public const string Paired = nameof(Paired);
        public const string Refused = nameof(Refused);
        public const string Closed = nameof(Closed);

        public const string NotEnabled = nameof(NotEnabled);
        public const string NoCertificate = nameof(NoCertificate);
        public const string NoInvitation = nameof(NoInvitation);
        public const string AttemptsExhausted = nameof(AttemptsExhausted);
        public const string InvalidShare = nameof(InvalidShare);
        public const string NotConfirmed = nameof(NotConfirmed);
        public const string ConfirmationMismatch = nameof(ConfirmationMismatch);
        public const string InvitationEnded = nameof(InvitationEnded);
    }

    private static class RejectReason
    {
        public const string SubnetPolicy = nameof(SubnetPolicy);
        public const string HandshakeFailed = nameof(HandshakeFailed);
        public const string ServerBusy = nameof(ServerBusy);
        public const string HandshakeTimeout = nameof(HandshakeTimeout);
        public const string ClosedDuringSetup = nameof(ClosedDuringSetup);
        public const string InvalidHello = nameof(InvalidHello);
        public const string NotPaired = nameof(NotPaired);
        public const string IdentityMismatch = nameof(IdentityMismatch);
        public const string Error = nameof(Error);
    }

    /// <summary>The same-subnet policy refused a client in the connection options callback.</summary>
    private sealed class InboundRefusedException(IPEndPoint remote)
        : Exception("Refused by the same-subnet policy.")
    {
        public IPEndPoint Remote { get; } = remote;
    }

    // SPAKE2 over the invitation code (#28): request (the joiner's share) →
    // challenge (this side's share and confirmation) → confirm (the joiner's
    // confirmation) → response. Every request that gets past the checks
    // below costs the invitation one attempt, before any work it causes.
    private async Task HandlePairingAsync(
        QuicConnection connection,
        QuicStream stream,
        PairingRequestEvent request,
        CancellationToken ct)
    {
        var remote = connection.RemoteEndPoint;
        if (_pairing is null || _pinnedPeers is null)
        {
            await RefusePairingAsync(stream, request, remote, PairingLog.NotEnabled, PairingReasons.NotEnabled, ct).ConfigureAwait(false);
        }
        else if (connection.RemoteCertificate is not X509Certificate2 clientCertificate)
        {
            await RefusePairingAsync(stream, request, remote, PairingLog.NoCertificate, PairingReasons.NoCertificate, ct).ConfigureAwait(false);
        }
        else if (!_pairing.TryBeginAttempt(out var attempt, out var refusal))
        {
            var exhausted = refusal == PairingAttemptRefusal.AttemptsExhausted;
            await RefusePairingAsync(
                stream, request, remote,
                exhausted ? PairingLog.AttemptsExhausted : PairingLog.NoInvitation,
                exhausted ? PairingReasons.AttemptsExhausted : PairingReasons.NoInvitation,
                ct).ConfigureAwait(false);
        }
        else
        {
            try
            {
                await RunPairingAttemptAsync(stream, request, remote, clientCertificate, attempt, ct).ConfigureAwait(false);
            }
            finally
            {
                // Changes nothing when the attempt completed or already ended.
                if (attempt.Fail())
                {
                    _logger.LogWarning(
                        KvmLogEvents.NativePairing,
                        "Native pairing invitation {Outcome} after {Attempts} failed attempts",
                        PairingLog.Closed, PairingService.MaxAttempts);
                }
            }
        }

        // CloseAsync is an immediate close: the joiner's read fails with
        // "Connection aborted by peer" even for an answer that was already
        // sent, leaving it unpaired while this side has consumed the
        // invitation and pinned its certificate. The joiner closes the
        // connection once it has read the answer (its read side ending is
        // that signal, as it never finishes its write side), so wait for
        // that, bounded by PairingCloseGrace and by server shutdown, then
        // close either way.
        try
        {
            await stream.ReadsClosed.WaitAsync(PairingCloseGrace, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is QuicException or TimeoutException or OperationCanceledException)
        {
            // QuicException: the joiner closed the connection (the normal end).
        }

        // The joiner will reconnect in pinning mode. The caller disposes.
        try
        {
            await connection.CloseAsync(0x00).ConfigureAwait(false);
        }
        catch { /* best-effort */ }
    }

    private async Task RunPairingAttemptAsync(
        QuicStream stream,
        PairingRequestEvent request,
        IPEndPoint remote,
        X509Certificate2 clientCertificate,
        PairingAttempt attempt,
        CancellationToken ct)
    {
        // Both sides put the machines and the certificates they saw into the
        // transcript: a relay that terminates TLS shows each side another
        // certificate, so the confirmations cannot match.
        var joinerName = request.DisplayName ?? string.Empty;
        var joiner = new PairingParty(
            request.Origin, joinerName, PeerCertificateStore.ComputeFingerprint(clientCertificate));
        var inviter = new PairingParty(
            _selfId, _selfName, PeerCertificateStore.ComputeFingerprint(_serverCertificate));
        var spake = Spake2.Start(Spake2Role.Inviter, attempt.Invitation.Pin);
        if (!spake.TryFinish(request.Share, joiner, inviter, out var confirmation))
        {
            await RefusePairingAsync(stream, request, remote, PairingLog.InvalidShare, PairingReasons.InvalidShare, ct).ConfigureAwait(false);
            return;
        }

        PairingConfirmEvent? confirm;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(_limits.HandshakeTimeout);
            try
            {
                await SendAsync(stream, new PairingChallengeEvent
                {
                    Origin = _selfId,
                    Target = request.Origin,
                    TimestampUnixNs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
                    DisplayName = _selfName,
                    Share = spake.Share,
                    Confirmation = confirmation.Mine,
                }, deadline.Token).ConfigureAwait(false);
                confirm = await NativeEventCodec.DecodeAsync(
                    stream, NativeQuicConstants.MaxHandshakeFrameBytes, onUnknownType: null, deadline.Token).ConfigureAwait(false)
                    as PairingConfirmEvent;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && ex is OperationCanceledException or QuicException or IOException
                    or InvalidDataException or NotSupportedException or JsonException)
            {
                confirm = null;
            }
        }

        if (confirm is null)
        {
            // The joiner closed, timed out or sent something else. A joiner
            // whose check of this side's confirmation failed (a wrong code,
            // or a relay in the middle) closes without confirming.
            LogPairingRefused(remote, PairingLog.NotConfirmed);
            return;
        }

        if (!confirmation.Verify(confirm.Confirmation))
        {
            await RefusePairingAsync(stream, request, remote, PairingLog.ConfirmationMismatch, PairingReasons.CodeMismatch, ct).ConfigureAwait(false);
            return;
        }

        if (!attempt.TryComplete())
        {
            // Replaced, cancelled or expired while this attempt ran.
            await RefusePairingAsync(stream, request, remote, PairingLog.InvitationEnded, PairingReasons.InvitationClosed, ct).ConfigureAwait(false);
            return;
        }

        _pinnedPeers!.Upsert(new PairedPeer(
            Id: request.Origin.Value,
            Name: joinerName,
            FingerprintHex: joiner.FingerprintHex,
            PairedAtUnixSeconds: DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        await _pinnedPeers.SaveAsync(ct).ConfigureAwait(false);
        _logger.LogInformation(
            KvmLogEvents.NativePairing,
            "Native pairing with {Endpoint}: {Outcome}, peer {PeerId} '{Name}'",
            EndpointText.Format(remote), PairingLog.Paired, request.Origin, joinerName);
        await SendAsync(stream, PairingResponse(request, accepted: true, PairingReasons.Paired), ct).ConfigureAwait(false);
    }

    private async Task RefusePairingAsync(
        QuicStream stream, PairingRequestEvent request, IPEndPoint remote, string logReason, string reason, CancellationToken ct)
    {
        LogPairingRefused(remote, logReason);
        await SendAsync(stream, PairingResponse(request, accepted: false, reason), ct).ConfigureAwait(false);
    }

    private PairingResponseEvent PairingResponse(PairingRequestEvent request, bool accepted, string reason) => new()
    {
        Origin = _selfId,
        Target = request.Origin,
        TimestampUnixNs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
        Accepted = accepted,
        DisplayName = _selfName,
        Reason = reason,
    };

    // One line per Reason and RejectLogInterval, like LogRejected.
    private void LogPairingRefused(IPEndPoint remote, string reason)
    {
        var gate = _rejectLog.Check("pairing:" + reason);
        if (!gate.Emit)
        {
            return;
        }

        _logger.LogWarning(
            KvmLogEvents.NativePairing,
            "Native pairing with {Endpoint}: {Outcome} ({Reason}), {AttemptsLeft} attempts left ({NotLogged} not logged before)",
            EndpointText.Format(remote), PairingLog.Refused, reason, _pairing?.AttemptsLeft ?? 0, gate.Suppressed);
    }

    private static async Task SendAsync(QuicStream stream, InputEvent evt, CancellationToken ct)
    {
        await stream.WriteAsync(NativeEventCodec.Encode(evt), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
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
            LogRejected(LogLevel.Warning, (sender as QuicConnection)?.RemoteEndPoint, RejectReason.NotPaired);
            return false;
        }

        var fingerprint = PeerCertificateStore.ComputeFingerprint(x);
        if (_pinnedPeers.Contains(fingerprint))
        {
            return true;
        }

        // Pairing window: while an invitation is open and has attempts left,
        // an unknown certificate may reach the pairing handler; only a
        // SPAKE2 run that proves the invitation code gets it pinned (#28).
        if (_pairing is not null && _pairing.AttemptsLeft > 0)
        {
            _logger.LogDebug(
                "Client fp={Fingerprint} not pinned but pairing invitation is open; allowing handshake",
                fingerprint);
            return true;
        }

        // Once per minute (#27): every unpaired client used to log a Warning.
        _logger.LogDebug("Client SPKI fingerprint {Fingerprint} is not pinned; rejecting", fingerprint);
        LogRejected(LogLevel.Warning, (sender as QuicConnection)?.RemoteEndPoint, RejectReason.NotPaired);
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

        // A handler that finishes from now on finds the writer complete and
        // closes its own peer. A peer already queued has no owner: left open it
        // keeps answering the client's keepalives, and the client never dials
        // the server that replaces this one.
        _peers.Writer.TryComplete();
        while (_peers.Reader.TryRead(out var unread))
        {
            try { await unread.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        _cts?.Dispose();
    }
}
