using OtakKvm.App.ViewModels;
using OtakKvm.Input.State;

namespace OtakKvm.App.Tests;

public class EasyMouseModePresentationTests
{
    [Fact]
    public void Options_OfferEveryEasyMouseModeInEnumOrder()
    {
        // The App carries the mode as a string; a value added to
        // EasyMouseMode must get a selector entry and a label here.
        EasyMouseModePresentation.Options.Select(o => o.Value)
            .ShouldBe(Enum.GetNames<EasyMouseMode>());
        foreach (var option in EasyMouseModePresentation.Options)
        {
            option.Label.ShouldNotBe(option.Value, $"EasyMouseMode.{option.Value} has no label");
        }
    }

    [Theory]
    [InlineData("Ctrl", "Ctrl")]
    [InlineData("shift", "Shift")]
    [InlineData("ENABLE", "Enable")]
    public void Find_IgnoresCase(string mode, string value)
    {
        EasyMouseModePresentation.Find(mode)!.Value.ShouldBe(value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Hover")]
    public void Find_UnknownOrMissing_IsNull(string? mode)
    {
        EasyMouseModePresentation.Find(mode).ShouldBeNull();
    }
}
