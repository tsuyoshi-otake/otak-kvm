using OtakKvm.App.Updates;

namespace OtakKvm.App.Tests.Updates;

public class UpdateScheduleTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 26, 3, 0, 0, TimeSpan.Zero);

    private readonly SetClock _clock = new(Start);

    // 0.5 leaves the backoff unspread and gives half of the hourly jitter.
    private UpdateSchedule NewSchedule() => new(_clock, () => 0.5);

    private void AssertDueAfter(UpdateSchedule schedule, TimeSpan delay)
    {
        var from = _clock.Now;
        _clock.Now = from + delay - TimeSpan.FromSeconds(1);
        schedule.IsDue.ShouldBeFalse($"due before {delay}");
        _clock.Now = from + delay;
        schedule.IsDue.ShouldBeTrue($"not due after {delay}");
    }

    [Fact]
    public void TheFirstCheck_IsDueAtOnce() => NewSchedule().IsDue.ShouldBeTrue();

    [Fact]
    public void AfterACheckThatWorked_TheNextOneIsDueInAnHourPlusJitter()
    {
        var schedule = NewSchedule();
        schedule.Succeeded();
        AssertDueAfter(schedule, TimeSpan.FromMinutes(62.5));
    }

    [Fact]
    public void Failures_WaitLongerEachTime_UpToAnHour_AndASuccessResetsThem()
    {
        var schedule = NewSchedule();
        foreach (var minutes in new[] { 5, 10, 20, 40, 60, 60 })
        {
            schedule.Failed(serverRetryAt: null);
            AssertDueAfter(schedule, TimeSpan.FromMinutes(minutes));
        }

        schedule.Succeeded();
        schedule.Failed(serverRetryAt: null);
        AssertDueAfter(schedule, TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void AWaitGitHubAskedFor_IsKept_AndBlocksAClickToo()
    {
        var schedule = NewSchedule();
        schedule.Failed(Start.AddMinutes(30));

        schedule.IsBlocked.ShouldBeTrue();
        schedule.BlockedUntil.ShouldBe(Start.AddMinutes(30));
        AssertDueAfter(schedule, TimeSpan.FromMinutes(30));
        schedule.IsBlocked.ShouldBeFalse();
    }

    [Fact]
    public void AShortWaitFromGitHub_DoesNotShortenTheBackoff()
    {
        var schedule = NewSchedule();
        schedule.Failed(Start.AddSeconds(10));
        AssertDueAfter(schedule, TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void AnAbsurdWaitFromGitHub_IsCappedAtSixHours()
    {
        var schedule = NewSchedule();
        schedule.Failed(DateTimeOffset.MaxValue);
        AssertDueAfter(schedule, TimeSpan.FromHours(6));
    }

    [Fact]
    public void AWaitThatIsAlreadyOver_BlocksNothing()
    {
        var schedule = NewSchedule();
        schedule.Failed(Start.AddMinutes(-1));
        schedule.IsBlocked.ShouldBeFalse();
    }

    [Fact]
    public void AClockSetBack_MakesTheCheckDue_InsteadOfStallingIt()
    {
        var schedule = NewSchedule();
        schedule.Failed(Start.AddHours(2));
        _clock.Now = Start.AddDays(-30);
        schedule.IsDue.ShouldBeTrue();
        schedule.IsBlocked.ShouldBeFalse();
    }
}
