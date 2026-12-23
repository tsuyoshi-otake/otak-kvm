using OtakKvm.App.ViewModels;
using OtakKvm.Transport.Legacy.Crypto;

namespace OtakKvm.App.Tests;

public class LegacyCompatPresentationTests
{
    [Theory]
    [InlineData("Garage", "Garage 2.2.1")]
    [InlineData("PowerToys", "PowerToys 0.100 以前")]
    [InlineData("PowerToysSalted", "PowerToys 0.101〜0.102")]
    [InlineData("PowerToysAuthenticated", "PowerToys 0.103 以降")]
    [InlineData(null, "—")]
    [InlineData("", "—")]
    [InlineData("FutureMode", "FutureMode")]
    public void Label_MapsServiceNames(string? compat, string label)
    {
        LegacyCompatPresentation.Label(compat).ShouldBe(label);
    }

    [Fact]
    public void Options_OfferEveryMwbCompatInEnumOrder()
    {
        // The App carries compat as strings; a value added to MwbCompat must
        // get a selector entry and a label here.
        LegacyCompatPresentation.Options.Select(o => o.Value)
            .ShouldBe(Enum.GetNames<MwbCompat>());
        foreach (var option in LegacyCompatPresentation.Options)
        {
            option.Label.ShouldBe(LegacyCompatPresentation.Label(option.Value));
            option.Label.ShouldNotBe(option.Value, $"MwbCompat.{option.Value} has no label");
        }
    }

    [Fact]
    public void PeerOptions_StartWithInheritThenEveryMode()
    {
        var peer = LegacyCompatPresentation.PeerOptions;

        peer[0].ShouldBe(new LegacyCompatOption(string.Empty, "共通の設定"));
        peer.Skip(1).ShouldBe(LegacyCompatPresentation.Options);
    }
}
