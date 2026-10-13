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
    /// Largest first frame either side reads before the peer has proven it
    /// is a peer (a hello, a pairing request or answer): a few hundred
    /// bytes in practice, so a client cannot make the listener allocate a
    /// clipboard-sized buffer before it is known.
    /// </summary>
    public const int MaxHandshakeFrameBytes = 4096;

    /// <summary>
    /// How long either side waits for the other's first frame once the QUIC
    /// connection is up.
    /// </summary>
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// ALPN protocol list; QUIC connections must negotiate one of these.
    /// Stored as <see cref="List{T}"/> because <c>QuicListenerOptions</c>
    /// and <c>QuicClientConnectionOptions</c> require that concrete type.
    /// </summary>
    public static List<SslApplicationProtocol> AlpnProtocols() =>
        [new SslApplicationProtocol(Alpn)];
}
