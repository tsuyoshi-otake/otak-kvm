using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Core.Tests;

public class LogRateLimiterTests
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    [Fact]
    public void FirstOccurrence_EmitsWithNothingSuppressed()
    {
        var limiter = new LogRateLimiter<string>(Window, new DiagnosticManualClock());

        limiter.Check("a").ShouldBe(new LogGateDecision(true, 0));
    }

    [Fact]
    public void RepeatsInsideWindow_AreCountedNotEmitted()
    {
        var clock = new DiagnosticManualClock();
        var limiter = new LogRateLimiter<string>(Window, clock);
        limiter.Check("a");

        for (var i = 0; i < 5; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            limiter.Check("a").Emit.ShouldBeFalse();
        }

        limiter.PendingTotal.ShouldBe(5);
    }

    [Fact]
    public void FirstOccurrenceAfterWindow_EmitsWithTheSwallowedCount()
    {
        var clock = new DiagnosticManualClock();
        var limiter = new LogRateLimiter<string>(Window, clock);
        limiter.Check("a");
        limiter.Check("a");
        limiter.Check("a");

        clock.Advance(Window);
        var decision = limiter.Check("a");

        decision.ShouldBe(new LogGateDecision(true, 2));
        limiter.PendingTotal.ShouldBe(0);
    }

    [Fact]
    public void WindowRestartsAfterEachEmission()
    {
        var clock = new DiagnosticManualClock();
        var limiter = new LogRateLimiter<string>(Window, clock);
        limiter.Check("a");
        clock.Advance(Window);
        limiter.Check("a").Emit.ShouldBeTrue();

        clock.Advance(TimeSpan.FromSeconds(29));

        limiter.Check("a").Emit.ShouldBeFalse();
    }

    [Fact]
    public void Keys_AreIndependent()
    {
        var limiter = new LogRateLimiter<string>(Window, new DiagnosticManualClock());
        limiter.Check("a");

        limiter.Check("b").Emit.ShouldBeTrue();
        limiter.Check("a").Emit.ShouldBeFalse();
    }

    [Fact]
    public void Drain_WithoutForce_ReportsOnlyKeysWhoseWindowElapsed()
    {
        var clock = new DiagnosticManualClock();
        var limiter = new LogRateLimiter<string>(Window, clock);
        limiter.Check("old");
        limiter.Check("old");
        clock.Advance(TimeSpan.FromSeconds(20));
        limiter.Check("fresh");
        limiter.Check("fresh");
        clock.Advance(TimeSpan.FromSeconds(10));

        var reports = new List<SuppressedReport<string>>();
        var reported = limiter.Drain(reports.Add);

        reported.ShouldBe(1);
        reports.ShouldHaveSingleItem().ShouldBe(new SuppressedReport<string>("old", 1));
        limiter.PendingTotal.ShouldBe(1);
    }

    [Fact]
    public void Drain_WithForce_ReportsEveryPendingKeyOnceAndResetsThem()
    {
        var limiter = new LogRateLimiter<string>(Window, new DiagnosticManualClock());
        limiter.Check("a");
        limiter.Check("a");
        limiter.Check("b");
        limiter.Check("b");
        limiter.Check("b");
        limiter.Check("quiet");

        var reports = new List<SuppressedReport<string>>();
        var reported = limiter.Drain(reports.Add, force: true);

        reported.ShouldBe(2);
        reports.OrderBy(r => r.Key).ToArray().ShouldBe(
        [
            new SuppressedReport<string>("a", 1),
            new SuppressedReport<string>("b", 2),
        ]);
        limiter.Drain(_ => { }, force: true).ShouldBe(0);
    }

    [Fact]
    public void Drain_RestartsTheWindowSoASummaryIsRateLimitedToo()
    {
        var clock = new DiagnosticManualClock();
        var limiter = new LogRateLimiter<string>(Window, clock);
        limiter.Check("a");
        limiter.Check("a");
        clock.Advance(Window);
        limiter.Drain(_ => { }).ShouldBe(1);

        limiter.Check("a").Emit.ShouldBeFalse();
        limiter.Check("a");
        clock.Advance(TimeSpan.FromSeconds(10));
        limiter.Drain(_ => { }).ShouldBe(0);
    }

    [Fact]
    public void Forget_ReturnsTheUnreportedCountAndMakesTheNextOccurrenceAFirstOne()
    {
        var limiter = new LogRateLimiter<string>(Window, new DiagnosticManualClock());
        limiter.Check("a");
        limiter.Check("a");
        limiter.Check("a");

        limiter.Forget("a").ShouldBe(2);

        limiter.Check("a").ShouldBe(new LogGateDecision(true, 0));
        limiter.Forget("never-seen").ShouldBe(0);
    }

    [Fact]
    public void Window_MustBePositive()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new LogRateLimiter<string>(TimeSpan.Zero));
        Should.Throw<ArgumentOutOfRangeException>(() => new LogRateLimiter<string>(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void ConcurrentCalls_NeverLoseAnOccurrence()
    {
        const int threads = 8;
        const int perThread = 5_000;
        var limiter = new LogRateLimiter<int>(TimeSpan.FromHours(1));
        long emitted = 0;

        Parallel.For(0, threads, _ =>
        {
            for (var i = 0; i < perThread; i++)
            {
                if (limiter.Check(1).Emit)
                {
                    Interlocked.Increment(ref emitted);
                }
            }
        });

        emitted.ShouldBe(1);
        limiter.PendingTotal.ShouldBe((threads * perThread) - 1);
    }
}
