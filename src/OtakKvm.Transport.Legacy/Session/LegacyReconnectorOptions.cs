namespace OtakKvm.Transport.Legacy.Session;

/// <summary>
/// Optional knobs of a <see cref="LegacyReconnector"/>. The defaults are the
/// production behaviour; tests pin the clock and the jitter source.
/// </summary>
public sealed class LegacyReconnectorOptions
{
    /// <summary>
    /// A session that stayed up at least this long counts as healthy and
    /// resets the backoff to its first rung. A peer that drops right after
    /// the handshake keeps climbing the ladder instead of being redialled
    /// every second.
    /// </summary>
    public TimeSpan HealthySession { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// After a resume notification wakes the loop it waits this long before
    /// dialling, and every further notification in that window joins the
    /// same early round. A burst (several network events, a hotkey held
    /// down) therefore buys one round, not one per call.
    /// </summary>
    public TimeSpan WakeCoalescingWindow { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Clock for the backoff sleeps and session durations.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Uniform [0, 1) source for the ±20 % backoff jitter; null uses <see cref="Random.Shared"/>.</summary>
    public Func<double>? Random { get; init; }
}
