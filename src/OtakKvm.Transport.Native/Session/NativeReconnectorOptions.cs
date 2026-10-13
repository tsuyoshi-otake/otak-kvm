using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Transport.Native.Session;

/// <summary>Tunables of a <see cref="NativeReconnector"/>; the defaults match the legacy reconnector.</summary>
public sealed record NativeReconnectorOptions
{
    /// <summary>
    /// A session that stayed up at least this long resets the backoff to its
    /// first rung; one that drops right after the handshake keeps climbing.
    /// </summary>
    public TimeSpan HealthySession { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// After a resume notification wakes the loop it waits this long before
    /// dialling, and further notifications in that window join the same round.
    /// </summary>
    public TimeSpan WakeCoalescingWindow { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>First backoff delay (before jitter).</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Largest backoff delay (before jitter).</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often a long outage logs <see cref="KvmLogEvents.ReconnectStillFailing"/>.</summary>
    public TimeSpan StillFailingInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Source of uniform values in [0, 1) for the backoff jitter; tests pin it.</summary>
    public Func<double>? Random { get; init; }

    /// <summary>Where the loop reports its phase for the App; null reports nowhere.</summary>
    public ILinkStatusSink? Status { get; init; }
}
