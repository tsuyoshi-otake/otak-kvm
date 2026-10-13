using System.Net.Quic;

namespace OtakKvm.Transport.Native.Quic;

/// <summary>
/// How a native QUIC connection stays open while idle and notices a dead
/// peer (#29). Each side sends a PING every <see cref="KeepAliveInterval"/>
/// and closes the connection after <see cref="IdleTimeout"/> without a packet
/// from the peer. A connection uses the shorter idle timeout of its two
/// sides, so either side's keep-alive holds an idle session open, and a peer
/// that slept or lost its network ends the session within the idle timeout.
/// </summary>
/// <param name="KeepAliveInterval">
/// Time between PINGs; <see cref="Timeout.InfiniteTimeSpan"/> sends none.
/// </param>
/// <param name="IdleTimeout">Time without a packet from the peer after which the connection closes.</param>
public sealed record NativeQuicLiveness(TimeSpan KeepAliveInterval, TimeSpan IdleTimeout)
{
    /// <summary>A PING every 5 s; a peer silent for 15 s is gone.</summary>
    public static NativeQuicLiveness Default { get; } = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));

    /// <summary><paramref name="liveness"/>, or <see cref="Default"/> when null; refuses values QUIC cannot use.</summary>
    internal static NativeQuicLiveness Resolve(NativeQuicLiveness? liveness)
    {
        var resolved = liveness ?? Default;
        if (resolved.KeepAliveInterval != Timeout.InfiniteTimeSpan && resolved.KeepAliveInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(liveness), resolved.KeepAliveInterval,
                "KeepAliveInterval must be positive or Timeout.InfiniteTimeSpan.");
        }

        if (resolved.IdleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(liveness), resolved.IdleTimeout,
                "IdleTimeout must be positive.");
        }

        return resolved;
    }

    internal void ApplyTo(QuicConnectionOptions options)
    {
        options.KeepAliveInterval = KeepAliveInterval;
        options.IdleTimeout = IdleTimeout;
    }
}
