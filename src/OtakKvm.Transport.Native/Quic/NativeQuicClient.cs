#pragma warning disable CA2252   // System.Net.Quic is marked Preview in net10.0 RC

using System.Net;
using System.Net.Quic;
using System.Net.Security;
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
    public static async Task<QuicPeer> ConnectAsync(
        EndPoint remote,
        X509Certificate2 clientCertificate,
        MachineId selfId,
        string selfName,
        ILogger? logger = null,
        CancellationToken ct = default,
        PeerCertificateStore? pinnedPeers = null)
    {
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(clientCertificate);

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
        try
        {
            var stream = await connection.OpenOutboundStreamAsync(
                QuicStreamType.Bidirectional, ct).ConfigureAwait(false);

            var hello = new PeerHelloEvent
            {
                Origin = selfId,
                Target = MachineId.None,
                TimestampUnixNs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
                DisplayName = selfName,
                Version = "otak-kvm/1",
            };
            await stream.WriteAsync(NativeEventCodec.Encode(hello), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);

            var peerHello = (await NativeEventCodec.DecodeAsync(stream, ct).ConfigureAwait(false))
                as PeerHelloEvent
                ?? throw new InvalidOperationException(
                    "Server did not respond with PeerHelloEvent.");

            return QuicPeer.FromEstablishedConnection(
                connection, stream, peerHello.Origin, peerHello.DisplayName, logger);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
