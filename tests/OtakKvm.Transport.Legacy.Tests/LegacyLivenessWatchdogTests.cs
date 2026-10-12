using System.Net.Sockets;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// When a legacy session counts as silent for too long (#2). Times are
/// plain offsets, so every case is exact and instant.
/// </summary>
public class LegacyLivenessWatchdogTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(15);

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static LegacyLivenessWatchdog Watchdog(TimeSpan? maxSilence = null) =>
        new(LegacyLiveness.Default with { MaxSilence = maxSilence }, TimeSpan.Zero);

    [Fact]
    public void Default_IsFifteenSecondsIdle_NoMaxSilence_FiveSecondWrites()
    {
        LegacyLiveness.Default.IdleTimeout.ShouldBe(Idle);
        LegacyLiveness.Default.MaxSilence.ShouldBeNull();
        LegacyLiveness.Default.WriteTimeout.ShouldBe(S(5));
    }

    [Fact]
    public void SilentPeer_WithoutMaxSilence_NeverExpires()
    {
        var watchdog = Watchdog();

        var check = watchdog.Check(S(3600));

        check.Expired.ShouldBeFalse();
        check.Limit.ShouldBeNull();
        check.Steady.ShouldBeFalse();
        check.Silence.ShouldBe(S(3600));
        check.CheckAgainIn.ShouldBe(Idle);
    }

    [Fact]
    public void MwbLikePeer_BurstThenMinuteHeartbeats_NeverExpires()
    {
        // MWB answers the handshake and our Hello with a few heartbeats,
        // then sends one every 1 to 5 minutes.
        var watchdog = Watchdog();
        watchdog.FrameReceived(S(0.1), heartbeat: true);
        watchdog.FrameReceived(S(0.2), heartbeat: true);
        watchdog.FrameReceived(S(5), heartbeat: true);

        for (var minute = 1; minute <= 10; minute++)
        {
            watchdog.Check(S((minute * 60) - 1)).Expired.ShouldBeFalse();
            watchdog.FrameReceived(S(minute * 60), heartbeat: true);
        }

        watchdog.Check(S(900)).Steady.ShouldBeFalse();
    }

    [Fact]
    public void SteadyHeartbeats_ArmTheIdleTimeout_AfterTwiceIt()
    {
        var watchdog = Watchdog();
        for (var t = 0; t < 30; t += 5)
        {
            watchdog.FrameReceived(S(t), heartbeat: true);
        }

        // 0..25 s: 25 s of steady heartbeats, still under 2 x 15 s.
        watchdog.Check(S(25)).Steady.ShouldBeFalse();

        watchdog.FrameReceived(S(30), heartbeat: true);
        var check = watchdog.Check(S(30));
        check.Steady.ShouldBeTrue();
        check.Limit.ShouldBe(Idle);
        check.CheckAgainIn.ShouldBe(Idle);

        watchdog.Check(S(44.9)).Expired.ShouldBeFalse();
        var expired = watchdog.Check(S(45));
        expired.Expired.ShouldBeTrue();
        expired.Silence.ShouldBe(Idle);
        expired.Limit.ShouldBe(Idle);
        expired.CheckAgainIn.ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public void AGapAboveHalfTheIdleTimeout_RestartsTheSteadyStreak()
    {
        var watchdog = Watchdog();
        watchdog.FrameReceived(S(0), heartbeat: true);
        watchdog.FrameReceived(S(7.5), heartbeat: true);   // exactly half: still steady
        watchdog.FrameReceived(S(15.6), heartbeat: true);  // 8.1 s gap: restarts at 15.6
        watchdog.FrameReceived(S(20), heartbeat: true);
        watchdog.FrameReceived(S(30), heartbeat: true);    // 10 s gap: restarts at 30
        watchdog.FrameReceived(S(35), heartbeat: true);
        watchdog.FrameReceived(S(40), heartbeat: true);
        watchdog.FrameReceived(S(45), heartbeat: true);
        watchdog.FrameReceived(S(50), heartbeat: true);
        watchdog.FrameReceived(S(55), heartbeat: true);

        watchdog.Check(S(55)).Steady.ShouldBeFalse();

        watchdog.FrameReceived(S(60), heartbeat: true);    // 30 s since 30
        watchdog.Check(S(60)).Steady.ShouldBeTrue();
    }

    [Fact]
    public void ExactlyHalfTheIdleTimeout_StaysSteady()
    {
        var watchdog = Watchdog();
        for (var t = 0.0; t <= 30; t += 7.5)
        {
            watchdog.FrameReceived(S(t), heartbeat: true);
        }

        watchdog.Check(S(30)).Steady.ShouldBeTrue();
    }

    [Fact]
    public void OtherFrames_ResetTheSilence_ButDoNotCountAsHeartbeats()
    {
        var watchdog = Watchdog(maxSilence: S(60));
        for (var t = 0; t <= 60; t += 1)
        {
            watchdog.FrameReceived(S(t), heartbeat: false);
        }

        var check = watchdog.Check(S(100));
        check.Steady.ShouldBeFalse();
        check.Silence.ShouldBe(S(40));
        check.Limit.ShouldBe(S(60));
        check.CheckAgainIn.ShouldBe(S(20));
    }

    [Fact]
    public void Steady_StaysSteadyThroughTheSilenceThatEndsIt()
    {
        // Once steady, a long silence is exactly what must end the session,
        // so the silence itself never turns the idle timeout off again.
        var watchdog = Watchdog();
        for (var t = 0; t <= 30; t += 5)
        {
            watchdog.FrameReceived(S(t), heartbeat: true);
        }

        watchdog.Check(S(40)).Steady.ShouldBeTrue();
        watchdog.Check(S(45)).Expired.ShouldBeTrue();
    }

    [Fact]
    public void MaxSilence_ExpiresASilentPeer()
    {
        var watchdog = Watchdog(maxSilence: S(120));

        var early = watchdog.Check(S(100));
        early.Expired.ShouldBeFalse();
        early.Limit.ShouldBe(S(120));
        early.CheckAgainIn.ShouldBe(S(20));

        var late = watchdog.Check(S(120));
        late.Expired.ShouldBeTrue();
        late.Steady.ShouldBeFalse();
    }

    [Fact]
    public void Steady_UsesTheSmallerOfIdleAndMaxSilence()
    {
        var shortMax = Watchdog(maxSilence: S(10));
        var longMax = Watchdog(maxSilence: S(120));
        foreach (var w in new[] { shortMax, longMax })
        {
            for (var t = 0; t <= 30; t += 5)
            {
                w.FrameReceived(S(t), heartbeat: true);
            }
        }

        shortMax.Check(S(31)).Limit.ShouldBe(S(10));
        longMax.Check(S(31)).Limit.ShouldBe(Idle);
    }

    [Fact]
    public void InvalidOptions_Throw()
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => new LegacyLivenessWatchdog(LegacyLiveness.Default with { IdleTimeout = TimeSpan.Zero }, TimeSpan.Zero));
        Should.Throw<ArgumentOutOfRangeException>(
            () => new LegacyLivenessWatchdog(LegacyLiveness.Default with { MaxSilence = TimeSpan.Zero }, TimeSpan.Zero));
        Should.Throw<ArgumentNullException>(() => new LegacyLivenessWatchdog(null!, TimeSpan.Zero));
    }

    [Fact]
    public void StartedAt_IsWhereTheSilenceStarts()
    {
        var watchdog = new LegacyLivenessWatchdog(LegacyLiveness.Default with { MaxSilence = S(10) }, S(100));

        watchdog.Check(S(105)).Silence.ShouldBe(S(5));
        watchdog.Check(S(110)).Expired.ShouldBeTrue();
    }

    [Theory]
    [InlineData(SocketError.ConnectionReset, "Reset")]
    [InlineData(SocketError.ConnectionAborted, "Aborted")]
    [InlineData(SocketError.TimedOut, "TcpTimeout")]
    [InlineData(SocketError.OperationAborted, "OperationAborted")]
    public void EndReason_FromASocketErrorAnywhereInTheChain(SocketError error, string expected)
    {
        LegacyEndReason.FromException(new SocketException((int)error)).ShouldBe(expected);
        LegacyEndReason.FromException(new IOException("read failed", new SocketException((int)error))).ShouldBe(expected);
    }

    [Fact]
    public void EndReason_WithoutASocketError_IsException()
    {
        LegacyEndReason.FromException(new IOException("read failed")).ShouldBe("Exception");
        LegacyEndReason.FromException(new InvalidOperationException()).ShouldBe("Exception");
    }
}
