using System.Net.Sockets;

namespace OtakKvm.Transport.Legacy.Session;

/// <summary>
/// How a legacy session notices that its peer is gone without waiting for
/// TCP's own retransmission timeout (about 20 s on Windows).
/// </summary>
/// <remarks>
/// MWB sends a heartbeat only every 1 to 5 minutes (once a minute when it
/// blocks the screen saver), and nothing at all over a connection whose
/// machine is not in its matrix (<c>Common.SkSend</c> skips it). A receive
/// timeout shorter than that would drop healthy MWB sessions, so
/// <see cref="IdleTimeout"/> only applies once the peer has shown that it
/// heartbeats steadily, as otak-kvm does every 5 s. A dead host is found by
/// the TCP probes (<see cref="LegacyTcpProbes"/>) instead.
/// </remarks>
public sealed record LegacyLiveness
{
    /// <summary>Idle timeout 15 s, no limit for a silent peer, write timeout 5 s.</summary>
    public static LegacyLiveness Default { get; } = new();

    /// <summary>
    /// Silence that ends the session once the peer has sent heartbeats
    /// steadily (no gap above half this value) for twice this value.
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Silence that ends the session whether or not the peer heartbeats;
    /// <c>null</c> (the default) never does, see the remarks.
    /// </summary>
    public TimeSpan? MaxSilence { get; init; }

    /// <summary>
    /// One write that takes longer ends the session: the peer stopped
    /// reading, and TCP keeps a connection with a closed receive window
    /// open forever.
    /// </summary>
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>Result of <see cref="LegacyLivenessWatchdog.Check"/>.</summary>
/// <param name="Expired">The session has been silent for <paramref name="Limit"/> or longer.</param>
/// <param name="Silence">Time since the last frame (or the start).</param>
/// <param name="Limit">Silence that ends the session right now; <c>null</c> when none applies.</param>
/// <param name="Steady">The peer has heartbeated steadily, so <see cref="LegacyLiveness.IdleTimeout"/> applies.</param>
/// <param name="CheckAgainIn">When to check next.</param>
internal readonly record struct LivenessCheck(
    bool Expired, TimeSpan Silence, TimeSpan? Limit, bool Steady, TimeSpan CheckAgainIn);

/// <summary>
/// Decides when a legacy session has been silent for too long. Times are
/// offsets on one monotonic clock chosen by the caller. Thread-safe: the
/// read pump reports frames while the liveness pump checks.
/// </summary>
internal sealed class LegacyLivenessWatchdog
{
    private readonly Lock _gate = new();
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan? _maxSilence;
    private TimeSpan _lastFrameAt;
    private TimeSpan? _lastHeartbeatAt;
    private TimeSpan _steadySince;
    private bool _steady;

    public LegacyLivenessWatchdog(LegacyLiveness options, TimeSpan startedAt)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.IdleTimeout, TimeSpan.Zero, nameof(options));
        if (options.MaxSilence is { } maxSilence)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxSilence, TimeSpan.Zero, nameof(options));
        }

        _idleTimeout = options.IdleTimeout;
        _maxSilence = options.MaxSilence;
        _lastFrameAt = startedAt;
    }

    /// <summary>
    /// The longest gap between heartbeats that still counts as steady: half
    /// the idle timeout, so one late heartbeat never ends a session.
    /// </summary>
    private TimeSpan SteadyGap => _idleTimeout / 2;

    /// <summary>
    /// How long heartbeats must stay steady before the idle timeout applies:
    /// twice the timeout, so the few heartbeats MWB sends right after the
    /// handshake (and in reply to our Hello) never count.
    /// </summary>
    private TimeSpan SteadyAfter => _idleTimeout * 2;

    /// <summary>Any frame arrived at <paramref name="at"/>; <paramref name="heartbeat"/> when it was a heartbeat.</summary>
    public void FrameReceived(TimeSpan at, bool heartbeat)
    {
        lock (_gate)
        {
            _lastFrameAt = at;
            if (!heartbeat)
            {
                return;
            }

            if (_lastHeartbeatAt is not { } previous || at - previous > SteadyGap)
            {
                _steadySince = at;
            }

            _lastHeartbeatAt = at;
            if (!_steady && at - _steadySince >= SteadyAfter)
            {
                _steady = true;
            }
        }
    }

    public LivenessCheck Check(TimeSpan now)
    {
        lock (_gate)
        {
            var silence = now - _lastFrameAt;
            var limit = _steady ? Min(_idleTimeout, _maxSilence) : _maxSilence;
            if (limit is not { } l)
            {
                // Nothing to enforce yet. The peer may turn steady at any
                // frame, and then its deadline is at most one idle timeout
                // away, so look again after that long.
                return new LivenessCheck(false, silence, null, _steady, _idleTimeout);
            }

            return silence >= l
                ? new LivenessCheck(true, silence, l, _steady, TimeSpan.Zero)
                : new LivenessCheck(false, silence, l, _steady, l - silence);
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan? b) => b is { } v && v < a ? v : a;
}

/// <summary>
/// The <c>Reason</c> of the 1021 PumpEnded / 1022 PumpFailed line that
/// says why a legacy session ended.
/// </summary>
internal static class LegacyEndReason
{
    /// <summary>The peer closed the connection (FIN), or it ended mid-frame.</summary>
    public const string StreamEnded = "StreamEnded";

    /// <summary>The peer's stack reset the connection (RST).</summary>
    public const string Reset = "Reset";

    /// <summary>The local stack aborted the connection.</summary>
    public const string Aborted = "Aborted";

    /// <summary>TCP gave up on keep-alive probes or retransmissions: the peer host is gone.</summary>
    public const string TcpTimeout = "TcpTimeout";

    /// <summary>One write did not finish within <see cref="LegacyLiveness.WriteTimeout"/>.</summary>
    public const string WriteTimeout = "WriteTimeout";

    /// <summary>Nothing arrived for the limit of <see cref="LegacyLivenessWatchdog"/>.</summary>
    public const string IdleTimeout = "IdleTimeout";

    /// <summary>Too many packets with a bad magic number or checksum (MWB's own rule).</summary>
    public const string InvalidPacketThreshold = "InvalidPacketThreshold";

    /// <summary>Any other failure; the exception is on the line.</summary>
    public const string Exception = "Exception";

    /// <summary>
    /// Disposed by its owner (shutdown, or the reconnector found the socket
    /// closed before the read pump did) before any pump saw a reason.
    /// </summary>
    public const string Disposed = "Disposed";

    /// <summary>A pump failed because the session had already ended for the reason logged before.</summary>
    public const string AfterSessionEnded = "AfterSessionEnded";

    /// <summary>
    /// The reason for a pump exception: the socket error when there is one
    /// anywhere in the chain (an <see cref="IOException"/> usually wraps it).
    /// </summary>
    public static string FromException(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException se)
            {
                return se.SocketErrorCode switch
                {
                    SocketError.ConnectionReset => Reset,
                    SocketError.ConnectionAborted => Aborted,
                    SocketError.TimedOut => TcpTimeout,
                    _ => se.SocketErrorCode.ToString(),
                };
            }
        }

        return Exception;
    }
}

/// <summary>
/// TCP-level probes for legacy sockets, so a peer that vanished (sleep,
/// Wi-Fi lost, cable pulled) is found within about 8 to 13 s instead of
/// TCP's default of about 20 s: 8 s of probes or retransmissions, after up
/// to 5 s until the next heartbeat is due.
/// </summary>
internal static class LegacyTcpProbes
{
    /// <summary>Idle time before the first keep-alive probe.</summary>
    public const int KeepAliveTimeSeconds = 5;

    /// <summary>Time between unanswered keep-alive probes.</summary>
    public const int KeepAliveIntervalSeconds = 1;

    /// <summary>Unanswered probes that end the connection: 5 s + 3 x 1 s = 8 s.</summary>
    public const int KeepAliveRetryCount = 3;

    /// <summary>
    /// How long unacknowledged data is retransmitted before the connection
    /// fails. Keep-alive probes only run on an idle connection; ours sends
    /// a heartbeat every 5 s, so this bounds the common case.
    /// </summary>
    public const int MaxRetransmitSeconds = 8;

    /// <summary>Winsock <c>TCP_MAXRT</c>; .NET has no named option for it.</summary>
    internal const SocketOptionName TcpMaxRetransmitTime = (SocketOptionName)5;

    /// <summary>
    /// Sets every probe option it can. Returns the names of the options the
    /// OS refused (older Windows builds lack some), so the caller can log
    /// them; the connection still works with TCP's defaults.
    /// </summary>
    public static IReadOnlyList<string> Apply(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);

        var refused = new List<string>();
        Set(socket, SocketOptionLevel.Socket, SocketOptionName.KeepAlive, 1, nameof(SocketOptionName.KeepAlive), refused);
        Set(socket, SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, KeepAliveTimeSeconds, nameof(SocketOptionName.TcpKeepAliveTime), refused);
        Set(socket, SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, KeepAliveIntervalSeconds, nameof(SocketOptionName.TcpKeepAliveInterval), refused);
        Set(socket, SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, KeepAliveRetryCount, nameof(SocketOptionName.TcpKeepAliveRetryCount), refused);
        if (OperatingSystem.IsWindows())
        {
            Set(socket, SocketOptionLevel.Tcp, TcpMaxRetransmitTime, MaxRetransmitSeconds, "TcpMaxRetransmitTime", refused);
        }

        return refused;
    }

    private static void Set(
        Socket socket, SocketOptionLevel level, SocketOptionName name, int value, string label, List<string> refused)
    {
        try
        {
            socket.SetSocketOption(level, name, value);
        }
        catch (SocketException)
        {
            refused.Add(label);
        }
    }
}
