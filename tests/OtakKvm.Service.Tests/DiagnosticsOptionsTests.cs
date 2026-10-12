using Serilog.Events;

namespace OtakKvm.Service.Tests;

public sealed class DiagnosticsOptionsTests
{
    [Fact]
    public void Defaults_MatchTheDocumentedValues()
    {
        var options = new DiagnosticsOptions();

        options.Enabled.ShouldBeTrue();
        options.MinimumLevel.ShouldBe("Debug");
        options.EffectiveMinimumLevel.ShouldBe(LogEventLevel.Debug);
        options.MinimumLevelIsValid.ShouldBeTrue();
        options.HealthInterval.ShouldBe(TimeSpan.FromSeconds(60));
        options.RetainedDays.ShouldBe(14);
        options.RetainedFileCount.ShouldBe(30);
        options.MaxFileSizeMegabytes.ShouldBe(20);
    }

    [Theory]
    [InlineData("Verbose", LogEventLevel.Verbose)]
    [InlineData("debug", LogEventLevel.Debug)]
    [InlineData("INFORMATION", LogEventLevel.Information)]
    [InlineData("Warning", LogEventLevel.Warning)]
    [InlineData("Error", LogEventLevel.Error)]
    public void MinimumLevel_IsParsedCaseInsensitively(string text, LogEventLevel expected)
    {
        var options = new DiagnosticsOptions { MinimumLevel = text };

        options.MinimumLevelIsValid.ShouldBeTrue();
        options.EffectiveMinimumLevel.ShouldBe(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("chatty")]
    [InlineData("42")]
    public void UnknownMinimumLevel_FallsBackToDebugAndIsReportedInvalid(string text)
    {
        var options = new DiagnosticsOptions { MinimumLevel = text };

        options.MinimumLevelIsValid.ShouldBeFalse();
        options.EffectiveMinimumLevel.ShouldBe(LogEventLevel.Debug);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveHealthInterval_TurnsTheSnapshotOff(int seconds)
    {
        new DiagnosticsOptions { HealthIntervalSeconds = seconds }.HealthInterval.ShouldBeNull();
    }

    [Fact]
    public void PositiveHealthInterval_IsReportedInSeconds()
    {
        new DiagnosticsOptions { HealthIntervalSeconds = 5 }.HealthInterval.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void SectionPath_IsUnderTheOtakKvmSection()
    {
        DiagnosticsOptions.SectionPath.ShouldBe("OtakKvm:Diagnostics");
    }
}
