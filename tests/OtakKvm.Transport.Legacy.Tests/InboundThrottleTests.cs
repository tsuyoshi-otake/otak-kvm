using System.Net;
using OtakKvm.Transport.Legacy.Server;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// The MWB listeners' admission: caps on connections in setup, the cooldown
/// after failed setups, the source key and the one-line-per-interval
/// rejection log (#33).
/// </summary>
public sealed class InboundThrottleTests
{
    private static readonly IPAddress A = IPAddress.Parse("192.0.2.1");
    private static readonly IPAddress B = IPAddress.Parse("192.0.2.2");
    private static readonly IPAddress C = IPAddress.Parse("192.0.2.3");
    private static readonly IPAddress D = IPAddress.Parse("192.0.2.4");
    private static readonly IPAddress E = IPAddress.Parse("192.0.2.5");

    private readonly ManualTime _time = new(new DateTimeOffset(2026, 10, 13, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void ThirdConnectionInSetup_FromOneSource_IsRefusedAsSourceBusy()
    {
        var throttle = new InboundThrottle(time: _time);

        using var first = Admit(throttle, A);
        using var second = Admit(throttle, A);

        Refusal(throttle, A).ShouldBe("SourceBusy");
        throttle.Refused.ShouldBe(1);
        using var other = Admit(throttle, B);
    }

    [Fact]
    public void FifthConnectionInSetup_FromAnotherSource_IsRefusedAsServerBusy_UntilOneEnds()
    {
        var throttle = new InboundThrottle(time: _time);
        var admissions = new[] { A, B, C, D }.Select(address => Admit(throttle, address)).ToArray();

        Refusal(throttle, E).ShouldBe("ServerBusy");

        admissions[0].Succeed();
        using var fifth = Admit(throttle, E);
        foreach (var admission in admissions)
        {
            admission.Dispose();
        }
    }

    [Fact]
    public void ThreeFailedSetups_StartTheCooldown_WhichEndsAfterItsLength()
    {
        var throttle = new InboundThrottle(time: _time);
        Fail(throttle, A, times: 3);

        Refusal(throttle, A).ShouldBe("SourceCoolingDown");
        _time.Advance(TimeSpan.FromSeconds(29));
        Refusal(throttle, A).ShouldBe("SourceCoolingDown");
        using var other = Admit(throttle, B);

        _time.Advance(TimeSpan.FromSeconds(1));
        using var afterCooldown = Admit(throttle, A);
        throttle.Refused.ShouldBe(2);
    }

    [Fact]
    public void TheCooldown_StartsTheFailureCountAgain()
    {
        // A cooldown shorter than the window, so the window alone would not.
        var limits = InboundThrottleLimits.Default with { Cooldown = TimeSpan.FromSeconds(10) };
        var throttle = new InboundThrottle(limits, _time);
        Fail(throttle, A, times: 3);
        _time.Advance(TimeSpan.FromSeconds(10));

        Fail(throttle, A, times: 2);

        using var third = Admit(throttle, A);
    }

    [Fact]
    public void FailuresFurtherApartThanTheWindow_DoNotAddUp()
    {
        var throttle = new InboundThrottle(time: _time);
        Fail(throttle, A, times: 2);
        _time.Advance(TimeSpan.FromSeconds(30));

        // Would have started the cooldown if all four counted.
        Fail(throttle, A, times: 2);

        // The third failure of the window that restarted 30 s in.
        Fail(throttle, A, times: 1);
        Refusal(throttle, A).ShouldBe("SourceCoolingDown");
    }

    [Fact]
    public void ASuccessfulSetup_ClearsTheFailures()
    {
        var throttle = new InboundThrottle(time: _time);
        Fail(throttle, A, times: 2);

        Admit(throttle, A).Succeed();
        Fail(throttle, A, times: 2);

        using var next = Admit(throttle, A);
    }

    [Fact]
    public void TheWindow_StartsAtTheFirstFailureAfterASuccess()
    {
        var throttle = new InboundThrottle(time: _time);
        Fail(throttle, A, times: 1);
        Admit(throttle, A).Succeed();
        _time.Advance(TimeSpan.FromSeconds(20));
        Fail(throttle, A, times: 1);
        _time.Advance(TimeSpan.FromSeconds(11));

        // 11 s after the window started, 31 s after the failure before the success.
        Fail(throttle, A, times: 2);
        Refusal(throttle, A).ShouldBe("SourceCoolingDown");
    }

    [Fact]
    public void AnAdmission_EndsOnlyOnce()
    {
        var throttle = new InboundThrottle(time: _time);
        var first = Admit(throttle, A);
        using var second = Admit(throttle, A);

        first.Succeed();
        first.Dispose();
        first.Dispose();

        using var third = Admit(throttle, A);
        Refusal(throttle, A).ShouldBe("SourceBusy");
    }

    [Fact]
    public void DisposingAFailedAdmissionTwice_CountsOneFailure()
    {
        var throttle = new InboundThrottle(time: _time);
        var admission = Admit(throttle, A);
        admission.Dispose();
        admission.Dispose();

        Fail(throttle, A, times: 1);

        using var next = Admit(throttle, A);
    }

    [Theory]
    [InlineData("::ffff:192.0.2.7", "192.0.2.7")]
    [InlineData("192.0.2.7", "192.0.2.7")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::")]
    [InlineData("fe80::1234:5678%7", "fe80::1234:5678")]
    public void ASource_IsTheIpv4Address_TheGlobalIpv6Slash64_OrTheWholeLinkLocalAddress(string address, string source)
    {
        var key = InboundThrottle.SourceOf(IPAddress.Parse(address));

        key.ShouldBe(IPAddress.Parse(source));
        key.ToString().ShouldBe(source);
    }

    [Fact]
    public void AddressesOfOneGlobalSlash64_ShareTheSourceCap_ButLinkLocalAddressesDoNot()
    {
        var throttle = new InboundThrottle(time: _time);
        using var first = Admit(throttle, IPAddress.Parse("2001:db8:1:2::1"));
        using var second = Admit(throttle, IPAddress.Parse("2001:db8:1:2::2"));
        Refusal(throttle, IPAddress.Parse("2001:db8:1:2::3")).ShouldBe("SourceBusy");

        using var linkLocal1 = Admit(throttle, IPAddress.Parse("fe80::1%3"));
        using var linkLocal2 = Admit(throttle, IPAddress.Parse("fe80::2%3"));
        Refusal(throttle, IPAddress.Parse("fe80::3%3")).ShouldBe("ServerBusy");
    }

    [Fact]
    public void Rejections_AreLoggedOncePerSourceAndInterval_WithTheNumberLeftOut()
    {
        var throttle = new InboundThrottle(time: _time);

        Log(throttle, A).ShouldBe((true, 0));
        Log(throttle, A).ShouldBe((false, 0));
        _time.Advance(TimeSpan.FromSeconds(59));
        Log(throttle, A).ShouldBe((false, 0));
        Log(throttle, B).ShouldBe((true, 0));

        _time.Advance(TimeSpan.FromSeconds(1));
        Log(throttle, A).ShouldBe((true, 2));
        Log(throttle, A).ShouldBe((false, 0));
        _time.Advance(TimeSpan.FromSeconds(60));
        Log(throttle, A).ShouldBe((true, 1));
    }

    [Fact]
    public void TheSourceSeenLongestAgo_IsForgottenFirst_UnlessItHasAConnectionInSetup()
    {
        var limits = InboundThrottleLimits.Default with { MaxTrackedSources = 2 };
        var throttle = new InboundThrottle(limits, _time);

        using var busy = Admit(throttle, A);
        _time.Advance(TimeSpan.FromSeconds(1));
        Fail(throttle, B, times: 2);
        _time.Advance(TimeSpan.FromSeconds(1));
        Log(throttle, C).ShouldBe((true, 0));

        // B was forgotten with its two failures, A was kept with its connection.
        Fail(throttle, B, times: 1);
        using var b = Admit(throttle, B);
        using var secondA = Admit(throttle, A);
        Refusal(throttle, A).ShouldBe("SourceBusy");
    }

    [Fact]
    public void ASourceSeenAgain_IsForgottenAfterTheOnesSeenSince()
    {
        var limits = InboundThrottleLimits.Default with { MaxTrackedSources = 2 };
        var throttle = new InboundThrottle(limits, _time);

        Fail(throttle, A, times: 2);
        _time.Advance(TimeSpan.FromSeconds(1));
        Log(throttle, B).ShouldBe((true, 0));
        _time.Advance(TimeSpan.FromSeconds(1));
        Log(throttle, A).ShouldBe((true, 0));
        _time.Advance(TimeSpan.FromSeconds(1));
        Log(throttle, C).ShouldBe((true, 0));

        // C took B's place; A kept its two failures.
        Fail(throttle, A, times: 1);
        Refusal(throttle, A).ShouldBe("SourceCoolingDown");
    }

    [Theory]
    [InlineData(0, 2, 3, 1024)]
    [InlineData(4, 0, 3, 1024)]
    [InlineData(4, 2, 0, 1024)]
    [InlineData(4, 2, 3, 0)]
    public void LimitsBelowOne_AreRejected(int inProgress, int perSource, int failures, int tracked)
    {
        var limits = InboundThrottleLimits.Default with
        {
            MaxInProgress = inProgress,
            MaxInProgressPerSource = perSource,
            FailuresBeforeCooldown = failures,
            MaxTrackedSources = tracked,
        };

        Should.Throw<ArgumentOutOfRangeException>(() => new InboundThrottle(limits));
    }

    private static InboundAdmission Admit(InboundThrottle throttle, IPAddress address)
    {
        throttle.TryAdmit(address, out var admission, out var refusal).ShouldBeTrue(refusal);
        return admission;
    }

    private static string Refusal(InboundThrottle throttle, IPAddress address)
    {
        throttle.TryAdmit(address, out var admission, out var refusal).ShouldBeFalse();
        admission.ShouldBeNull();
        return refusal;
    }

    private static void Fail(InboundThrottle throttle, IPAddress address, int times)
    {
        for (var i = 0; i < times; i++)
        {
            Admit(throttle, address).Dispose();
        }
    }

    private static (bool Logged, int NotLogged) Log(InboundThrottle throttle, IPAddress address)
    {
        var logged = throttle.ShouldLogRejection(address, out var notLogged);
        return (logged, notLogged);
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
