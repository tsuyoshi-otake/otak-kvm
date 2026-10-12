using OtakKvm.App.Views;

namespace OtakKvm.App.Tests;

public class AboutVersionTests
{
    [Theory]
    [InlineData("1.2.3+0123456789abcdef0123", "1.2.3 (0123456)")]
    [InlineData("1.2.3+abc", "1.2.3 (abc)")]
    [InlineData("2.0.0-beta.1", "2.0.0-beta.1")]
    public void FormatVersion_ShortensTheCommitSuffix(string informational, string expected)
    {
        AboutView.FormatVersion(informational, new Version(9, 9, 9, 9)).ShouldBe(expected);
    }

    [Fact]
    public void FormatVersion_NoInformationalVersion_FallsBackToAssemblyVersion()
    {
        AboutView.FormatVersion(null, new Version(1, 4, 2, 0)).ShouldBe("1.4.2");
    }
}
