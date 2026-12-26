using OtakKvm.App.Updates;

namespace OtakKvm.App.Tests.Updates;

public class LatestReleaseTests
{
    private static readonly Version Current = new(0, 1, 15);

    [Fact]
    public void ANewerRelease_IsAnUpdate_WithItsMsi()
    {
        var update = LatestRelease.FindUpdate(ReleaseJson.Of("0.1.16"), Current).ShouldNotBeNull();

        update.Version.ShouldBe(new Version(0, 1, 16));
        update.Download.AbsoluteUri.ShouldBe(
            "https://github.com/tsuyoshi-otake/otak-kvm/releases/download/v0.1.16/otak-kvm-0.1.16.msi");
        update.Size.ShouldBe(10035200);
        update.Sha256.ShouldBe(ReleaseJson.Hash);
        update.FileName.ShouldBe("otak-kvm-0.1.16.msi");
    }

    [Theory]
    [InlineData("0.1.15", false)]
    [InlineData("0.1.14", false)]
    [InlineData("0.0.99", false)]
    [InlineData("0.1.100", true)]   // by number, not by text
    [InlineData("0.2.0", true)]
    [InlineData("1.0.0", true)]
    public void OnlyAStrictlyNewerVersion_IsAnUpdate(string version, bool expected) =>
        (LatestRelease.FindUpdate(ReleaseJson.Of(version), Current) is not null).ShouldBe(expected);

    [Fact]
    public void ADraftOrAPrerelease_IsNoUpdate()
    {
        LatestRelease.FindUpdate(ReleaseJson.Of("0.1.16", draft: "true"), Current).ShouldBeNull();
        LatestRelease.FindUpdate(ReleaseJson.Of("0.1.16", prerelease: "true"), Current).ShouldBeNull();
    }

    [Theory]
    [InlineData("0.1.16")]
    [InlineData("v0.1")]
    [InlineData("v0.1.16.1")]
    [InlineData("v0.1.16-beta")]
    [InlineData("v0.1.016")]
    [InlineData("v0.1.16/..")]
    [InlineData("v 0.1.16")]
    [InlineData("v0.1.999999")]
    [InlineData("v0.1.16\\n")]
    public void ATagThatIsNotAVersion_IsRefused(string tag) =>
        Should.Throw<UnusableReleaseException>(() => LatestRelease.FindUpdate(ReleaseJson.Of("0.1.16", tag: tag), Current));

    [Theory]
    [InlineData("https://github.com/someone-else/otak-kvm/releases/download/v0.1.16/otak-kvm-0.1.16.msi")]
    [InlineData("https://github.com/tsuyoshi-otake/otak-kvm/releases/download/v0.1.15/otak-kvm-0.1.16.msi")]
    [InlineData("http://github.com/tsuyoshi-otake/otak-kvm/releases/download/v0.1.16/otak-kvm-0.1.16.msi")]
    [InlineData("https://github.com.example.com/tsuyoshi-otake/otak-kvm/releases/download/v0.1.16/otak-kvm-0.1.16.msi")]
    public void AnMsiFromAnywhereElse_IsRefused(string url) =>
        Should.Throw<UnusableReleaseException>(() => LatestRelease.FindUpdate(ReleaseJson.Of("0.1.16", url: url), Current));

    [Fact]
    public void AReleaseWithoutExactlyOneMsi_IsRefused()
    {
        Should.Throw<UnusableReleaseException>(
            () => LatestRelease.FindUpdate(ReleaseJson.Of("0.1.16", asset: "otak-kvm-0.1.17.msi"), Current));
        Should.Throw<UnusableReleaseException>(
            () => LatestRelease.FindUpdate(ReleaseJson.Of("0.1.16", copies: 2), Current));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"sha1:bd8189ec8ddd4f51cfde4f9b28ec86a16fbaf2e4\"")]
    [InlineData("\"sha256:bd81\"")]
    [InlineData("\"sha256:zz8189ec8ddd4f51cfde4f9b28ec86a16fbaf2e4233a53976077207b3af5844e\"")]
    public void AnMsiWithoutASha256_IsRefused(string digest) =>
        Should.Throw<UnusableReleaseException>(() => LatestRelease.FindUpdate(ReleaseJson.Of("0.1.16", digest: digest), Current));

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("209715201")]
    [InlineData("1.5")]
    [InlineData("\"10\"")]
    public void AnImpossibleSize_IsRefused(string size) =>
        Should.Throw<UnusableReleaseException>(() => LatestRelease.FindUpdate(ReleaseJson.Of("0.1.16", size: size), Current));

    [Theory]
    [InlineData("")]
    [InlineData("<html>")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"tag_name":7,"draft":false,"prerelease":false}""")]
    [InlineData("""{"tag_name":"v9.0.0","draft":false,"prerelease":false}""")]
    [InlineData("""{"tag_name":"v9.0.0","draft":false,"prerelease":false,"assets":[{}]}""")]
    public void SomethingThatIsNotARelease_IsRefused(string json) =>
        Should.Throw<UnusableReleaseException>(() => LatestRelease.FindUpdate(json, Current));

    [Theory]
    [InlineData("0.1.15+2b4c860389e0", "0.1.15")]
    [InlineData("0.1.15", "0.1.15")]
    [InlineData("0.2.0-beta.1+abc", "0.2.0")]
    [InlineData("nonsense", null)]
    [InlineData(null, null)]
    public void TheRunningVersion_IsReadFromTheInformationalVersion(string? text, string? expected) =>
        LatestRelease.ParseBuildVersion(text)?.ToString().ShouldBe(expected);
}
