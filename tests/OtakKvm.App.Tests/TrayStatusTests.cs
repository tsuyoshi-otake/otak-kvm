using OtakKvm.App.ViewModels;
using OtakKvm.Ipc;

namespace OtakKvm.App.Tests;

public class TrayStatusTests
{
    private static PeerSnapshot Peer(uint id, string name, string state) =>
        new(id, name, "Native", state);

    private static ServiceStatusSnapshot State(params PeerSnapshot[] peers) =>
        FakeStatusService.Snapshot(captureEnabled: true, peers);

    [Fact]
    public void StateFor_PeersListedButNoneLinkedUp_IsNotGreen()
    {
        // A lost or still-handshaking peer cannot receive input; a green
        // icon would claim otherwise.
        TrayStatus.StateFor(State(Peer(1, "desk", "Lost"), Peer(2, "laptop", "Handshaking")))
            .ShouldBe(TrayState.Connecting);
    }

    [Theory]
    [InlineData("Connected")]
    [InlineData("Degraded")]
    public void StateFor_AnyPeerLinkedUp_IsGreen(string state)
    {
        TrayStatus.StateFor(State(Peer(1, "desk", "Lost"), Peer(2, "laptop", state)))
            .ShouldBe(TrayState.Connected);
    }

    [Fact]
    public void StateFor_NoPeers_IsNotGreen()
    {
        TrayStatus.StateFor(State()).ShouldBe(TrayState.Connecting);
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

        var tip = TrayStatus.TooltipFor(state);

        tip.Length.ShouldBeLessThanOrEqualTo(TrayStatus.MaxTooltipLength);
        tip.ShouldEndWith("1 台の PC と接続中");
    }

    [Fact]
    public void TooltipFor_ShowsMachineProfileAndStatusInJapanese()
    {
        var state = State(Peer(1, "desk", "Lost")) with { ActiveProfile = "office" };

        TrayStatus.TooltipFor(state).ShouldBe("otak-kvm — test-pc（office）\n接続を待っています");
    }
}
