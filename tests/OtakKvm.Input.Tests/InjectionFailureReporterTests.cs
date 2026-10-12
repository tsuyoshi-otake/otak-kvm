using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.Injection;

namespace OtakKvm.Input.Tests;

public sealed class InjectionFailureReporterTests
{
    [Fact]
    public void Successes_WithoutAStreak_LogNothing()
    {
        var log = new DiagnosticLogCapture<InjectionFailureReporterTests>();
        var reporter = new InjectionFailureReporter(log);

        for (var i = 0; i < 100; i++)
        {
            reporter.Report(succeeded: true, "MouseMoveEvent", 0);
        }

        log.Entries.ShouldBeEmpty();
        reporter.TotalFailures.ShouldBe(0);
        reporter.IsFailing.ShouldBeFalse();
    }

    [Fact]
    public void AFailureStreak_LogsOneWarning_AndTheRecoveryCountsTheLostEvents()
    {
        var log = new DiagnosticLogCapture<InjectionFailureReporterTests>();
        var clock = new DiagnosticManualClock();
        var reporter = new InjectionFailureReporter(log, clock);

        // A locked workstation: every injection is rejected.
        reporter.Report(succeeded: false, "KeyEvent", 5);
        for (var i = 0; i < 499; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(10));
            reporter.Report(succeeded: false, "MouseMoveEvent", 5);
        }

        reporter.IsFailing.ShouldBeTrue();
        var failing = log.WithId(KvmLogEvents.InjectionFailing.Id).ShouldHaveSingleItem();
        failing.Level.ShouldBe(LogLevel.Warning);
        failing.Prop<string>("Type").ShouldBe("KeyEvent");
        failing.Prop<int>("Win32Error").ShouldBe(5);

        clock.Advance(TimeSpan.FromMilliseconds(10));
        reporter.Report(succeeded: true, "MouseMoveEvent", 0);
        reporter.Report(succeeded: true, "MouseMoveEvent", 0);

        var recovered = log.WithId(KvmLogEvents.InjectionRecovered.Id).ShouldHaveSingleItem();
        recovered.Level.ShouldBe(LogLevel.Information);
        recovered.Prop<long>("Failures").ShouldBe(500);
        recovered.Prop<long>("FailedForMs").ShouldBe(5000);
        log.Entries.Count.ShouldBe(2);
        reporter.IsFailing.ShouldBeFalse();
        reporter.TotalFailures.ShouldBe(500);
    }

    [Fact]
    public void ASecondStreak_IsReportedAgain_AndTotalsAccumulate()
    {
        var log = new DiagnosticLogCapture<InjectionFailureReporterTests>();
        var reporter = new InjectionFailureReporter(log, new DiagnosticManualClock());

        reporter.Report(false, "KeyEvent", 5);
        reporter.Report(true, "KeyEvent", 0);
        reporter.Report(false, "KeyEvent", 5);
        reporter.Report(false, "KeyEvent", 5);
        reporter.Report(true, "KeyEvent", 0);

        log.WithId(KvmLogEvents.InjectionFailing.Id).Count.ShouldBe(2);
        log.WithId(KvmLogEvents.InjectionRecovered.Id).Select(e => e.Prop<long>("Failures")).ShouldBe([1L, 2L]);
        reporter.TotalFailures.ShouldBe(3);
    }

    [Fact]
    public async Task ConcurrentFailures_OpenOneStreak()
    {
        var log = new DiagnosticLogCapture<InjectionFailureReporterTests>();
        var reporter = new InjectionFailureReporter(log);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 1000; i++)
            {
                reporter.Report(false, "KeyEvent", 5);
            }
        })));
        reporter.Report(true, "KeyEvent", 0);

        log.WithId(KvmLogEvents.InjectionFailing.Id).ShouldHaveSingleItem();
        log.WithId(KvmLogEvents.InjectionRecovered.Id).ShouldHaveSingleItem().Prop<long>("Failures").ShouldBe(8000);
    }
}
