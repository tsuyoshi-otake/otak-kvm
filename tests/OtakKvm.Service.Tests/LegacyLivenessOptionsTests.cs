using OtakKvm.Service;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Service.Tests;

/// <summary>
/// <see cref="OtakKvmOptions.LegacyMaxSilenceSeconds"/> reaches every
/// legacy session's liveness settings (#2); off by default because MWB
/// heartbeats only every 1 to 5 minutes.
/// </summary>
public class LegacyLivenessOptionsTests
{
    [Fact]
    public void Default_HasNoMaxSilence()
    {
        new OtakKvmOptions().LegacyMaxSilenceSeconds.ShouldBe(0);
        KvmWorker.LegacyLivenessFrom(new OtakKvmOptions()).ShouldBe(LegacyLiveness.Default);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    public void ZeroOrLess_IsOff(int seconds)
    {
        KvmWorker.LegacyLivenessFrom(new OtakKvmOptions { LegacyMaxSilenceSeconds = seconds })
            .MaxSilence.ShouldBeNull();
    }

    [Fact]
    public void Positive_SetsMaxSilence_AndKeepsTheOtherDefaults()
    {
        var liveness = KvmWorker.LegacyLivenessFrom(new OtakKvmOptions { LegacyMaxSilenceSeconds = 360 });

        liveness.MaxSilence.ShouldBe(TimeSpan.FromSeconds(360));
        liveness.IdleTimeout.ShouldBe(LegacyLiveness.Default.IdleTimeout);
        liveness.WriteTimeout.ShouldBe(LegacyLiveness.Default.WriteTimeout);
    }
}
