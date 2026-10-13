namespace OtakKvm.Transport.Native.Quic;

/// <summary>
/// Bounds on what an inbound QUIC client can hold on
/// <see cref="NativeQuicServer"/> before it is a session (#30).
/// </summary>
/// <param name="HandshakeTimeout">
/// Time from the accept to the client's first frame (a hello or a pairing
/// request); a client that has not sent it by then is closed.
/// </param>
/// <param name="MaxPendingHandshakes">
/// Accepted connections not yet a session, in all; one more is closed at
/// once.
/// </param>
public sealed record NativeQuicServerLimits(
    TimeSpan HandshakeTimeout,
    int MaxPendingHandshakes)
{
    /// <summary>
    /// A hello takes one round trip, so 10 s is generous on any LAN; 16 at
    /// once leaves room for every peer of a pool reconnecting together.
    /// </summary>
    public static NativeQuicServerLimits Default { get; } = new(
        HandshakeTimeout: NativeQuicConstants.DefaultHandshakeTimeout,
        MaxPendingHandshakes: 16);
}
