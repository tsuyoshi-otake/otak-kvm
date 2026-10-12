#pragma warning disable CA2252   // System.Net.Quic is marked Preview in net10.0 RC

using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Transport.Native.Codec;
using OtakKvm.Transport.Native.Pairing;

namespace OtakKvm.Transport.Native.Quic;

/// <summary>
/// Dials a remote otak-kvm native peer over QUIC. Performs the peer-hello
/// exchange and returns a ready <see cref="QuicPeer"/>.
/// </summary>
public static class NativeQuicClient
{
    /// <summary>
    /// Connect to <paramref name="remote"/>, negotiate ALPN, and exchange
    /// <see cref="PeerHelloEvent"/> messages. On any failure the underlying
    /// connection is disposed and an exception is thrown.
    /// </summary>
    /// <param name="handshakeTimeout">
    /// Time for the hello exchange once QUIC is connected (default
    /// <see cref="NativeQuicConstants.DefaultHandshakeTimeout"/>); a server
    /// that has not answered by then fails the call with
    /// <see cref="TimeoutException"/>.
    /// </param>
    public static async Task<QuicPeer> ConnectAsync(
        EndPoint remote,
        X509Certificate2 clientCertificate,
        MachineId selfId,
        string selfName,
        ILogger? logger = null,
        CancellationToken ct = default,
        PeerCertificateStore? pinnedPeers = null,
        TimeSpan? handshakeTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(clientCertificate);
        var timeout = ResolveHandshakeTimeout(handshakeTimeout);

        if (!QuicConnection.IsSupported)
        {
            throw new PlatformNotSupportedException(
                "QUIC is not available on this host (missing libmsquic).");
        }

        bool ValidateServerCertificate(
            object sender,
            X509Certificate? certificate,
            System.Security.Cryptography.X509Certificates.X509Chain? chain,
            System.Net.Security.SslPolicyErrors errors)
        {
            if (pinnedPeers is null)
            {
                return true;
            }

            if (certificate is not X509Certificate2 x)
            {
                return false;
            }

            var fingerprint = PeerCertificateStore.ComputeFingerprint(x);
            return pinnedPeers.Contains(fingerprint);
        }

        var options = new QuicClientConnectionOptions
        {
            RemoteEndPoint = remote,
            DefaultStreamErrorCode = 0x0A,
            DefaultCloseErrorCode = 0x0B,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = NativeQuicConstants.AlpnProtocols(),
                ClientCertificates = new X509CertificateCollection { clientCertificate },
                RemoteCertificateValidationCallback = ValidateServerCertificate,
            },
        };

        var connection = await QuicConnection.ConnectAsync(options, ct).ConfigureAwait(false);
        QuicStream? stream = null;
        try
        {
            var peerHello = await WithHandshakeDeadlineAsync(timeout, ct, async deadline =>
            {
                stream = await connection.OpenOutboundStreamAsync(
                    QuicStreamType.Bidirectional, deadline).ConfigureAwait(false);

                var hello = new PeerHelloEvent
                {
                    Origin = selfId,
                    Target = MachineId.None,
                    TimestampUnixNs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
                    DisplayName = selfName,
                    Version = "otak-kvm/1",
                };
                await stream.WriteAsync(NativeEventCodec.Encode(hello), deadline).ConfigureAwait(false);
                await stream.FlushAsync(deadline).ConfigureAwait(false);

                return await DecodeReplyAsync(stream, deadline).ConfigureAwait(false)
                    as PeerHelloEvent
                    ?? throw new InvalidOperationException(
                        "Server did not respond with PeerHelloEvent.");
            }).ConfigureAwait(false);

            var unpinned = pinnedPeers is null
                ? CancellationToken.None
                : AuthorizeServerHello(connection, peerHello, pinnedPeers);
            return QuicPeer.FromEstablishedConnection(
                connection, stream!, peerHello.Origin, peerHello.DisplayName, logger, PeerDirection.Outbound, unpinned);
        }
        catch
        {
            if (stream is not null)
            {
                try { await stream.DisposeAsync().ConfigureAwait(false); } catch { /* best-effort */ }
            }

            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // The server's hello must name the machine its certificate was paired
    // as (#27); the token ends the session when that pairing is removed.
    private static CancellationToken AuthorizeServerHello(
        QuicConnection connection, PeerHelloEvent hello, PeerCertificateStore pinnedPeers)
    {
        if (connection.RemoteCertificate is not X509Certificate2 certificate
            || !pinnedPeers.TryGetPinned(PeerCertificateStore.ComputeFingerprint(certificate), out var paired, out var unpinned))
        {
            throw new AuthenticationException("The server's certificate is no longer paired.");
        }

        if (paired.Id != hello.Origin.Value)
        {
            throw new AuthenticationException(
                "The server's hello names another machine than the one its certificate was paired as.");
        }

        return unpinned;
    }

    /// <summary>
    /// Perform a one-shot pairing handshake against <paramref name="remote"/>.
    /// The joiner presents the out-of-band-shared <paramref name="pin"/>;
    /// on success both sides persist each other's SPKI fingerprint to
    /// their respective <c>peers.json</c> stores, and the joiner returns
    /// the paired inviter's display name so the UI can confirm. The
    /// connection is torn down after the handshake — callers should
    /// reconnect in pinning mode for ongoing traffic.
    /// </summary>
    /// <param name="handshakeTimeout">
    /// Time for the request and its answer once QUIC is connected (default
    /// <see cref="NativeQuicConstants.DefaultHandshakeTimeout"/>); an inviter
    /// that has not answered by then fails the call with
    /// <see cref="TimeoutException"/>.
    /// </param>
    public static async Task<PairingOutcome> PairAsync(
        EndPoint remote,
        X509Certificate2 clientCertificate,
        MachineId selfId,
        string selfName,
        string pin,
        PeerCertificateStore localStore,
        CancellationToken ct = default,
        TimeSpan? handshakeTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(clientCertificate);
        ArgumentException.ThrowIfNullOrEmpty(pin);
        ArgumentNullException.ThrowIfNull(localStore);
        var timeout = ResolveHandshakeTimeout(handshakeTimeout);

        if (!QuicConnection.IsSupported)
        {
            throw new PlatformNotSupportedException(
                "QUIC is not available on this host (missing libmsquic).");
        }

        // Pairing runs in accept-any mode on both sides; the PIN — not the
        // cert chain — is what establishes trust.
        var options = new QuicClientConnectionOptions
        {
            RemoteEndPoint = remote,
            DefaultStreamErrorCode = 0x0A,
            DefaultCloseErrorCode = 0x0B,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = NativeQuicConstants.AlpnProtocols(),
                ClientCertificates = new X509CertificateCollection { clientCertificate },
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
        };

        var connection = await QuicConnection.ConnectAsync(options, ct).ConfigureAwait(false);
        try
        {
            var serverCert = connection.RemoteCertificate as X509Certificate2
                ?? throw new InvalidOperationException(
                    "Server did not present a certificate; cannot pair.");

            var response = await WithHandshakeDeadlineAsync(timeout, ct, async deadline =>
            {
                var stream = await connection.OpenOutboundStreamAsync(
                    QuicStreamType.Bidirectional, deadline).ConfigureAwait(false);

                var request = new PairingRequestEvent
                {
                    Origin = selfId,
                    Target = MachineId.None,
                    TimestampUnixNs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
                    Pin = pin,
                    DisplayName = selfName,
                };
                await stream.WriteAsync(NativeEventCodec.Encode(request), deadline).ConfigureAwait(false);
                await stream.FlushAsync(deadline).ConfigureAwait(false);

                return await DecodeReplyAsync(stream, deadline).ConfigureAwait(false)
                    as PairingResponseEvent
                    ?? throw new InvalidOperationException(
                        "Server did not respond with PairingResponseEvent.");
            }).ConfigureAwait(false);

            if (!response.Accepted)
            {
                return new PairingOutcome(false, response.DisplayName, null, response.Reason);
            }

            var fingerprint = PeerCertificateStore.ComputeFingerprint(serverCert);
            localStore.Upsert(new PairedPeer(
                Id: response.Origin.Value,
                Name: response.DisplayName,
                FingerprintHex: fingerprint,
                PairedAtUnixSeconds: DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            await localStore.SaveAsync(ct).ConfigureAwait(false);

            return new PairingOutcome(true, response.DisplayName, fingerprint, response.Reason);
        }
        finally
        {
            try
            {
                await connection.CloseAsync(0x00).ConfigureAwait(false);
            }
            catch { /* best-effort */ }
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static TimeSpan ResolveHandshakeTimeout(TimeSpan? handshakeTimeout)
    {
        var timeout = handshakeTimeout ?? NativeQuicConstants.DefaultHandshakeTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero, nameof(handshakeTimeout));
        return timeout;
    }

    // The answer comes before the server knows this client is a peer: it is
    // a small frame, never a clipboard-sized one.
    private static ValueTask<InputEvent?> DecodeReplyAsync(QuicStream stream, CancellationToken ct) =>
        NativeEventCodec.DecodeAsync(stream, NativeQuicConstants.MaxHandshakeFrameBytes, onUnknownType: null, ct);

    // QUIC bounds its own handshake; this bounds the exchange after it, so a
    // server that accepts and never answers cannot hold the caller (#30).
    private static async Task<T> WithHandshakeDeadlineAsync<T>(
        TimeSpan timeout, CancellationToken ct, Func<CancellationToken, Task<T>> exchange)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            return await exchange(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The peer did not answer within {timeout.TotalMilliseconds:0} ms.", ex);
        }
    }
}

/// <summary>
/// Result of <see cref="NativeQuicClient.PairAsync"/>. When
/// <see cref="Paired"/> is false, <see cref="Reason"/> explains why
/// (unknown PIN, expired, server refused, etc.).
/// </summary>
public sealed record PairingOutcome(
    bool Paired,
    string RemoteName,
    string? RemoteFingerprintHex,
    string? Reason);
