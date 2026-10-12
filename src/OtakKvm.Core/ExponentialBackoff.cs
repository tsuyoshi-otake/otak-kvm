namespace OtakKvm.Core;

/// <summary>
/// Retry delays that double from <see cref="Initial"/> up to
/// <see cref="Max"/>, each spread by ±<see cref="JitterFraction"/> so many
/// clients that failed together do not retry together. Not thread-safe:
/// one instance belongs to one retry loop.
/// </summary>
public sealed class ExponentialBackoff
{
    private readonly Func<double> _random;
    private int _failures;

    /// <param name="initial">Delay after the first failure (before jitter).</param>
    /// <param name="max">Upper bound of the un-jittered delay.</param>
    /// <param name="jitterFraction">0 disables jitter; 0.2 spreads each delay by ±20 %.</param>
    /// <param name="random">Source of uniform values in [0, 1); tests pin it.</param>
    public ExponentialBackoff(
        TimeSpan initial,
        TimeSpan max,
        double jitterFraction = 0.2,
        Func<double>? random = null)
    {
        if (initial <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(initial), "must be positive");
        }

        if (max < initial)
        {
            throw new ArgumentOutOfRangeException(nameof(max), "must be at least the initial delay");
        }

        if (jitterFraction is < 0 or >= 1)
        {
            throw new ArgumentOutOfRangeException(nameof(jitterFraction), "must be in [0, 1)");
        }

        Initial = initial;
        Max = max;
        JitterFraction = jitterFraction;
        _random = random ?? Random.Shared.NextDouble;
    }

    public TimeSpan Initial { get; }

    public TimeSpan Max { get; }

    public double JitterFraction { get; }

    /// <summary>Failures recorded since the last <see cref="Reset"/>.</summary>
    public int Failures => _failures;

    /// <summary>Record one failure and return how long to wait before the next try.</summary>
    public TimeSpan NextDelay()
    {
        _failures = _failures == int.MaxValue ? int.MaxValue : _failures + 1;
        var doublings = Math.Min(_failures - 1, 30);
        var baseTicks = Math.Min(Initial.Ticks * Math.Pow(2, doublings), Max.Ticks);
        var spread = 1 + (((_random() * 2) - 1) * JitterFraction);
        return TimeSpan.FromTicks((long)Math.Max(1, baseTicks * spread));
    }

    /// <summary>Back to the initial delay, e.g. after a success.</summary>
    public void Reset() => _failures = 0;
}
