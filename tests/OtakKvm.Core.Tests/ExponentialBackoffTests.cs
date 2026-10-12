using OtakKvm.Core;

namespace OtakKvm.Core.Tests;

public sealed class ExponentialBackoffTests
{
    [Fact]
    public void WithoutJitter_DoublesUpToTheMax()
    {
        var backoff = new ExponentialBackoff(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(1000), jitterFraction: 0);

        var delays = Enumerable.Range(0, 6).Select(_ => backoff.NextDelay().TotalMilliseconds).ToArray();

        delays.ShouldBe([100, 200, 400, 800, 1000, 1000]);
        backoff.Failures.ShouldBe(6);
    }

    [Fact]
    public void Reset_StartsOverAtTheInitialDelay()
    {
        var backoff = new ExponentialBackoff(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(10), jitterFraction: 0);
        backoff.NextDelay();
        backoff.NextDelay();

        backoff.Reset();

        backoff.Failures.ShouldBe(0);
        backoff.NextDelay().ShouldBe(TimeSpan.FromMilliseconds(100));
    }

    [Theory]
    [InlineData(0.0, 80)]
    [InlineData(0.5, 100)]
    [InlineData(0.999999, 120)]
    public void Jitter_SpreadsEachDelayWithinTheFraction(double random, double expectedMs)
    {
        var backoff = new ExponentialBackoff(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1), 0.2, () => random);

        backoff.NextDelay().TotalMilliseconds.ShouldBe(expectedMs, tolerance: 0.01);
    }

    [Fact]
    public void ManyFailures_NeverOverflow()
    {
        var backoff = new ExponentialBackoff(TimeSpan.FromMilliseconds(1), TimeSpan.FromMinutes(5), jitterFraction: 0);

        for (var i = 0; i < 1000; i++)
        {
            backoff.NextDelay();
        }

        backoff.NextDelay().ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void InvalidArguments_AreRejected()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new ExponentialBackoff(TimeSpan.Zero, TimeSpan.FromSeconds(1)));
        Should.Throw<ArgumentOutOfRangeException>(() => new ExponentialBackoff(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1)));
        Should.Throw<ArgumentOutOfRangeException>(() => new ExponentialBackoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), 1.0));
    }
}
