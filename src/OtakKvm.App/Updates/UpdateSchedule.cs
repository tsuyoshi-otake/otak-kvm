using OtakKvm.Core;

namespace OtakKvm.App.Updates;

/// <summary>
/// When the next automatic check is due (#86): at the start, about an hour
/// after a check that worked, and with growing delays after one that failed.
/// A wait GitHub asked for is always kept. Not thread-safe: the dispatcher
/// thread owns it.
/// </summary>
internal sealed class UpdateSchedule(TimeProvider time, Func<double>? random = null)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    internal static readonly TimeSpan MaxJitter = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan MaxServerWait = TimeSpan.FromHours(6);

    private readonly Func<double> _random = random ?? Random.Shared.NextDouble;
    private readonly ExponentialBackoff _backoff = new(TimeSpan.FromMinutes(5), Interval, random: random);
    private DateTimeOffset _scheduledAt = DateTimeOffset.MinValue;
    private DateTimeOffset _due = DateTimeOffset.MinValue;

    /// <summary>GitHub refuses requests until then; null when it does not.</summary>
    public DateTimeOffset? BlockedUntil { get; private set; }

    /// <summary>GitHub asked not to be called now, by a click either.</summary>
    public bool IsBlocked => BlockedUntil is { } until && !IsPast(until);

    public bool IsDue => IsPast(_due);

    public void Succeeded()
    {
        _backoff.Reset();
        BlockedUntil = null;
        ScheduleIn(Interval + (MaxJitter * _random()));
    }

    /// <param name="serverRetryAt">When GitHub said it answers again, if it did.</param>
    public void Failed(DateTimeOffset? serverRetryAt)
    {
        var now = time.GetUtcNow();
        BlockedUntil = serverRetryAt > now
            ? serverRetryAt < now + MaxServerWait ? serverRetryAt : now + MaxServerWait
            : null;
        ScheduleIn(_backoff.NextDelay());
        if (BlockedUntil > _due)
        {
            _due = BlockedUntil.Value;
        }
    }

    private void ScheduleIn(TimeSpan delay)
    {
        _scheduledAt = time.GetUtcNow();
        _due = _scheduledAt + delay;
    }

    // A clock set back would stall the checks for as long as it was moved.
    private bool IsPast(DateTimeOffset moment)
    {
        var now = time.GetUtcNow();
        return now >= moment || now < _scheduledAt;
    }
}
