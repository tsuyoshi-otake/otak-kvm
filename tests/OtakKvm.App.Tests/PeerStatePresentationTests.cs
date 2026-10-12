using OtakKvm.App.ViewModels;
using OtakKvm.Core;

namespace OtakKvm.App.Tests;

public class PeerStatePresentationTests
{
    [Theory]
    [InlineData("Discovered", "検出済み", StatusSeverity.Neutral)]
    [InlineData("Handshaking", "接続中…", StatusSeverity.Pending)]
    [InlineData("Connected", "接続済み", StatusSeverity.Ok)]
    [InlineData("Degraded", "不安定", StatusSeverity.Warning)]
    [InlineData("Lost", "切断（再接続中）", StatusSeverity.Error)]
    public void Describe_MapsEveryPeerState(string state, string label, StatusSeverity severity)
    {
        PeerStatePresentation.Describe(state).ShouldBe((label, severity));
    }

    [Fact]
    public void Describe_CoversEveryValueOfTheCoreEnum()
    {
        // A new PeerState added to Core must get a label here, not fall
        // through to the "unknown name" branch.
        foreach (var name in Enum.GetNames<PeerState>())
        {
            PeerStatePresentation.Describe(name).Label.ShouldNotBe(name, $"PeerState.{name} has no Japanese label");
        }
    }

    [Theory]
    [InlineData("Rebooting")]
    [InlineData("connected")]   // case matters: the Service sends enum names verbatim
    [InlineData("2")]           // numeric enum text is not a state name
    public void Describe_UnknownName_IsShownVerbatimAsNeutral(string state)
    {
        PeerStatePresentation.Describe(state).ShouldBe((state, StatusSeverity.Neutral));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Describe_Missing_IsUnknown(string? state)
    {
        PeerStatePresentation.Describe(state).ShouldBe(("不明", StatusSeverity.Neutral));
    }

    [Theory]
    [InlineData("Connected", true)]
    [InlineData("Degraded", true)]
    [InlineData("Discovered", false)]
    [InlineData("Handshaking", false)]
    [InlineData("Lost", false)]
    [InlineData("Ready", false)]
    [InlineData(null, false)]
    public void IsLinkUp_OnlyForStatesThatRouteInput(string? state, bool expected)
    {
        PeerStatePresentation.IsLinkUp(state).ShouldBe(expected);
    }

    [Theory]
    [InlineData("Native", "otak-kvm (QUIC)")]
    [InlineData("Legacy", "MWB 互換")]
    [InlineData(null, "不明")]
    [InlineData("Future", "Future")]
    public void KindLabel_NamesTheProtocol(string? kind, string expected)
    {
        PeerStatePresentation.KindLabel(kind).ShouldBe(expected);
    }

    [Fact]
    public void BrushFor_GivesEachSeverityADistinctFrozenBrush()
    {
        var brushes = Enum.GetValues<StatusSeverity>().Select(PeerStatePresentation.BrushFor).ToList();
        brushes.ShouldAllBe(b => b.IsFrozen);
        brushes.Select(b => b.Color).Distinct().Count().ShouldBe(brushes.Count);
    }
}
