using OtakKvm.App.ViewModels;
using OtakKvm.Ipc;

namespace OtakKvm.App.Tests;

public class TrayStatusTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 9, 0, 0, TimeSpan.Zero);

    private static PeerSnapshot Peer(uint id, string name, string state) =>
        new(id, name, "Native", state);

    private static ServiceStatusSnapshot State(params PeerSnapshot[] peers) =>
        FakeStatusService.Snapshot(captureEnabled: true, peers);

    private static LinkSnapshot Link(string target, string phase, TimeSpan downFor, string? kind = null) =>
        new(target, "Legacy", phase, kind is null ? null : new LinkErrorSnapshot(kind, "detail"),
            Now - downFor, LastSuccess: null, NextRetryAt: null, Attempts: 3);

    private static ListenerSnapshot Listener(string name, string endpoint, bool up, int? errorCode = null) =>
        new(name, endpoint, up, errorCode, up ? null : "failed");

    [Fact]
    public void StateFor_PeersListedButNoneLinkedUp_IsNotGreen()
    {
        // A lost or still-handshaking peer cannot receive input; a green
        // icon would claim otherwise.
        TrayStatus.StateFor(State(Peer(1, "desk", "Lost"), Peer(2, "laptop", "Handshaking")), Now)
            .ShouldBe(TrayState.Connecting);
    }

    [Theory]
    [InlineData("Connected")]
    [InlineData("Degraded")]
    public void StateFor_AnyPeerLinkedUp_IsGreen(string state)
    {
        TrayStatus.StateFor(State(Peer(1, "desk", "Lost"), Peer(2, "laptop", state)), Now)
            .ShouldBe(TrayState.Connected);
    }

    [Fact]
    public void StateFor_NoPeers_IsNotGreen()
    {
        TrayStatus.StateFor(State(), Now).ShouldBe(TrayState.Connecting);
    }

    [Fact]
    public void StateFor_ALinkDownForTenHours_IsRed_AndTheTooltipSaysWhyAndHowLong()
    {
        // The #14 case: a configured PC whose name does not resolve, retried
        // all night, used to look the same as "no PC configured".
        var state = State() with { Links = [Link("peer-pc", "Backoff", TimeSpan.FromHours(10), "NameResolution")] };

        TrayStatus.StateFor(state, Now).ShouldBe(TrayState.Error);
        TrayStatus.TooltipFor(state, Now).ShouldBe(
            "otak-kvm — test-pc\n接続している PC はありません\npeer-pc: 名前解決できません（10 時間）");
    }

    [Fact]
    public void StateFor_ALinkDownForLessThanTheGracePeriod_IsAReconnect_NotRed()
    {
        var justDown = TrayStatus.LinkGracePeriod - TimeSpan.FromSeconds(1);
        var state = State() with { Links = [Link("peer-pc", "Backoff", justDown, "Dropped")] };

        TrayStatus.StateFor(state, Now).ShouldBe(TrayState.Connecting);
        TrayStatus.ProblemsFor(state, Now).ShouldBeEmpty();
    }

    [Fact]
    public void StateFor_ALinkDownForExactlyTheGracePeriod_IsRed()
    {
        var state = State() with { Links = [Link("peer-pc", "Connecting", TrayStatus.LinkGracePeriod, "Timeout")] };

        TrayStatus.StateFor(state, Now).ShouldBe(TrayState.Error);
    }

    [Fact]
    public void StateFor_ALinkThatIsUp_IsNotAProblem_HoweverLongAgoItCameUp()
    {
        var state = State(Peer(1, "peer-pc", "Connected")) with
        {
            Links = [Link("peer-pc", "Up", TimeSpan.FromDays(3))],
        };

        TrayStatus.StateFor(state, Now).ShouldBe(TrayState.Connected);
    }

    [Fact]
    public void StateFor_OneLinkDownWhileAnotherPeerIsUp_IsStillRed()
    {
        // Green would hide the PC that cannot be reached.
        var state = State(Peer(1, "laptop", "Connected")) with
        {
            Links = [Link("desk", "Backoff", TimeSpan.FromMinutes(5), "Refused")],
        };

        TrayStatus.StateFor(state, Now).ShouldBe(TrayState.Error);
        TrayStatus.TooltipFor(state, Now).ShouldBe(
            "otak-kvm — test-pc\n1 台の PC と接続中\ndesk: 接続を拒否されました（5 分）");
    }

    [Fact]
    public void StateFor_AServiceThatDoesNotReportLinks_KeepsTheOldRule()
    {
        // An older Service leaves Links and Listeners out; that is not a problem.
        var state = State(Peer(1, "desk", "Lost")) with { Links = null, Listeners = null };

        TrayStatus.StateFor(state, Now).ShouldBe(TrayState.Connecting);
        TrayStatus.ProblemsFor(state, Now).ShouldBeEmpty();
    }

    [Fact]
    public void ProblemsFor_AListenerThatDidNotStart_NamesThePortAndTheReason()
    {
        var state = State() with
        {
            Listeners =
            [
                Listener("Native", "[::]:15201", up: true),
                Listener("Legacy", "[::]:15101", up: false, errorCode: 10048),
            ],
        };

        var problems = TrayStatus.ProblemsFor(state, Now);

        problems.ShouldHaveSingleItem().ShouldBe(new TrayProblem("listener:Legacy", "MWB 15101 番の待ち受けに失敗（ポート使用中）"));
        TrayStatus.StateFor(state, Now).ShouldBe(TrayState.Error);
    }

    [Theory]
    [InlineData("Native", "[::]:15201", 10013, "QUIC 15201 番の待ち受けに失敗（アクセス拒否）")]
    [InlineData("LegacyClipboard", "[::]:15100", 10049, "MWB クリップボード 15100 番の待ち受けに失敗（エラー 10049）")]
    [InlineData("Legacy", "[::]:15101", null, "MWB 15101 番の待ち受けに失敗")]
    [InlineData("Other", "not an endpoint", null, "Other の待ち受けに失敗")]
    public void ProblemsFor_ListenerWording(string name, string endpoint, int? errorCode, string expected)
    {
        var state = State() with { Listeners = [Listener(name, endpoint, up: false, errorCode)] };

        TrayStatus.ProblemsFor(state, Now).ShouldHaveSingleItem().Text.ShouldBe(expected);
    }

    [Fact]
    public void TooltipFor_ManyProblems_ShowsTheFirstAndCountsTheRest_WithinTheShellLimit()
    {
        var longName = new string('p', 80);
        var state = State() with
        {
            SelfName = new string('x', 60),
            ActiveProfile = "office",
            Links =
            [
                Link(longName, "Backoff", TimeSpan.FromDays(2), "Unreachable"),
                Link("b", "Backoff", TimeSpan.FromHours(1), "Timeout"),
                Link("c", "Backoff", TimeSpan.FromHours(1), "Timeout"),
            ],
            Listeners = [Listener("Legacy", "[::]:15101", up: false, errorCode: 10048), Listener("Native", "[::]:15201", up: false)],
        };

        var tip = TrayStatus.TooltipFor(state, Now);

        tip.Length.ShouldBeLessThanOrEqualTo(TrayStatus.MaxTooltipLength);
        tip.ShouldStartWith("otak-kvm");
        var lines = tip.Split('\n');
        lines.Length.ShouldBe(4);
        lines[1].ShouldBe("接続している PC はありません");
        lines[2].ShouldBe($"{longName[..39]}…: 到達できません（2 日）");
        lines[3].ShouldBe("ほか 4 件の問題があります");
    }

    [Fact]
    public void TooltipFor_TwoProblems_CountsTheSecond()
    {
        var state = State() with
        {
            Links = [Link("peer-pc", "Backoff", TimeSpan.FromHours(10), "NameResolution")],
            Listeners = [Listener("Legacy", "[::]:15101", up: false, errorCode: 10048)],
        };

        TrayStatus.TooltipFor(state, Now).ShouldBe(
            "otak-kvm — test-pc\n接続している PC はありません\npeer-pc: 名前解決できません（10 時間）\nほか 1 件の問題があります");
    }

    [Theory]
    [InlineData("NameResolution", "名前解決できません")]
    [InlineData("Unreachable", "到達できません")]
    [InlineData("Timeout", "応答がありません")]
    [InlineData("Refused", "接続を拒否されました")]
    [InlineData("Handshake", "認証または互換モードが合いません")]
    [InlineData("Dropped", "切断されました")]
    [InlineData("Other", "接続できません")]
    [InlineData("SomethingANewerServiceSends", "接続できません")]
    public void ReasonFor_EachKind(string kind, string expected)
    {
        TrayStatus.ReasonFor(new LinkErrorSnapshot(kind, "detail")).ShouldBe(expected);
    }

    [Fact]
    public void ReasonFor_NoErrorYet_IsAPlainFailure()
    {
        // Still on its first attempt after the grace period: no reason known.
        TrayStatus.ReasonFor(null).ShouldBe("接続できません");
    }

    [Theory]
    [InlineData(0, "0 秒")]
    [InlineData(59, "59 秒")]
    [InlineData(60, "1 分")]
    [InlineData(3599, "59 分")]
    [InlineData(3600, "1 時間")]
    [InlineData(36000, "10 時間")]
    [InlineData(86399, "23 時間")]
    [InlineData(86400, "1 日")]
    [InlineData(259200, "3 日")]
    public void DurationText_RoundsDownToWholeUnits(int seconds, string expected)
    {
        TrayStatus.DurationText(TimeSpan.FromSeconds(seconds)).ShouldBe(expected);
    }

    [Fact]
    public void DescribeNewProblems_ReportsOnlyProblemsThatWereNotThereBefore()
    {
        TrayProblem[] before = [new("link:desk", "desk: 応答がありません（1 分）")];
        TrayProblem[] after =
        [
            new("link:desk", "desk: 応答がありません（2 分）"),   // same problem, longer: not news
            new("listener:Legacy", "MWB 15101 番の待ち受けに失敗（ポート使用中）"),
        ];

        TrayStatus.DescribeNewProblems(before, after).ShouldBe("MWB 15101 番の待ち受けに失敗（ポート使用中）");
    }

    [Fact]
    public void DescribeNewProblems_NothingNew_IsSilent()
    {
        TrayProblem[] problems = [new("link:desk", "desk: 応答がありません（1 分）")];

        TrayStatus.DescribeNewProblems(problems, problems).ShouldBeNull();
        TrayStatus.DescribeNewProblems(problems, []).ShouldBeNull();
    }

    [Fact]
    public void DescribeNewProblems_FirstObservation_IsSilent()
    {
        // The icon and the tooltip already show it; startup is no news.
        TrayStatus.DescribeNewProblems(null, [new TrayProblem("link:desk", "desk")]).ShouldBeNull();
    }

    [Fact]
    public void DescribeNewProblems_ManyAtOnce_StaysShort()
    {
        var after = Enumerable.Range(1, 5).Select(i => new TrayProblem($"link:pc{i}", $"pc{i}")).ToArray();

        var lines = TrayStatus.DescribeNewProblems([], after)!.Split('\n');

        lines.ShouldBe(["pc1", "pc2", "ほか 3 件の問題があります"]);
    }

    [Fact]
    public void DescribeChanges_OnePcLeavesWhileAnotherJoins_NamesBoth()
    {
        // The peer count stays at one, so a count-based diff stays silent.
        var before = new[] { Peer(1, "desk", "Connected") };
        var after = new[] { Peer(2, "laptop", "Connected") };

        var text = TrayStatus.DescribeChanges(before, after);

        text.ShouldNotBeNull();
        text.ShouldContain("laptop と接続しました");
        text.ShouldContain("desk との接続が切れました");
    }

    [Fact]
    public void DescribeChanges_PeerStillListedButLost_IsReportedAsDisconnected()
    {
        var text = TrayStatus.DescribeChanges(
            [Peer(1, "desk", "Connected")], [Peer(1, "desk", "Lost")]);

        text.ShouldBe("desk との接続が切れました");
    }

    [Fact]
    public void DescribeChanges_NothingChanged_IsSilent()
    {
        PeerSnapshot[] peers = [Peer(1, "desk", "Connected"), Peer(2, "laptop", "Lost")];
        TrayStatus.DescribeChanges(peers, peers).ShouldBeNull();
    }

    [Fact]
    public void DescribeChanges_FirstObservation_IsSilent()
    {
        // Startup or the first answer after an outage is a baseline,
        // not a burst of "connected" toasts.
        TrayStatus.DescribeChanges(null, [Peer(1, "desk", "Connected")]).ShouldBeNull();
    }

    [Fact]
    public void DescribeChanges_ManyChanges_StaysShort()
    {
        var after = Enumerable.Range(1, 5)
            .Select(i => Peer((uint)i, $"pc{i}", "Connected"))
            .ToArray();

        var text = TrayStatus.DescribeChanges([], after);

        text.ShouldNotBeNull();
        var lines = text.Split('\n');
        lines.Length.ShouldBe(3);
        // Five changes: two named, three summarised.
        lines[^1].ShouldBe("ほか 3 件の変化があります");
    }

    [Fact]
    public void DescribeChanges_SamePcOnBothTransports_DoesNotThrow()
    {
        var both = new[]
        {
            new PeerSnapshot(7, "desk", "Native", "Connected"),
            new PeerSnapshot(7, "desk", "Legacy", "Connected"),
        };

        TrayStatus.DescribeChanges([], both).ShouldBe("desk と接続しました");
    }

    [Fact]
    public void TooltipFor_LongMachineName_FitsTheShellLimitAndKeepsTheStatus()
    {
        var state = State(Peer(1, "desk", "Connected")) with { SelfName = new string('x', 200) };

        var tip = TrayStatus.TooltipFor(state, Now);

        tip.Length.ShouldBeLessThanOrEqualTo(TrayStatus.MaxTooltipLength);
        tip.ShouldEndWith("1 台の PC と接続中");
    }

    [Fact]
    public void TooltipFor_ShowsMachineProfileAndStatusInJapanese()
    {
        var state = State(Peer(1, "desk", "Lost")) with { ActiveProfile = "office" };

        TrayStatus.TooltipFor(state, Now).ShouldBe("otak-kvm — test-pc（office）\n接続を待っています");
    }
}
