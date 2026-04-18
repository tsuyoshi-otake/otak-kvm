using System.Net.Security;

namespace OtakKvm.Transport.Native.Quic;

/// <summary>
/// Shared constants used by the native QUIC transport.
/// </summary>
public static class NativeQuicConstants
{
    /// <summary>
    /// ALPN identifier negotiated over TLS. Bumped on wire-breaking changes.
    /// </summary>
    public const string Alpn = "otak-kvm/1";

    /// <summary>
    /// Default UDP port for the native listener when no explicit port is
    /// configured. Chosen outside the MWB legacy range (15100-15101) and
    /// far from the ephemeral-port range.
    /// </summary>
    public const int DefaultListenerPort = 15201;

    /// <summary>
    /// ALPN protocol list; QUIC connections must negotiate one of these.
    /// Stored as <see cref="List{T}"/> because <c>QuicListenerOptions</c>
    /// and <c>QuicClientConnectionOptions</c> require that concrete type.
    /// </summary>
    public static List<SslApplicationProtocol> AlpnProtocols() =>
        [new SslApplicationProtocol(Alpn)];
}
