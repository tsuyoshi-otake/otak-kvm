using OtakKvm.App.Updates;

namespace OtakKvm.App.Tests.Updates;

public class MsiInstallerTests
{
    [Fact]
    public void TheInstall_ShowsProgressOnly_AndNeverRestartsWindows() =>
        MsiInstaller.Arguments(@"C:\Users\some one\otak-kvm-0.1.16.msi", startsAtSignIn: true)
            .ShouldBe(@"/i ""C:\Users\some one\otak-kvm-0.1.16.msi"" /qb /norestart");

    [Fact]
    public void AnInstallWithoutTheSignInStart_KeepsItOff() =>
        MsiInstaller.Arguments("x.msi", startsAtSignIn: false).ShouldEndWith(" AUTOSTART=0");

    [Theory]
    [InlineData(0, nameof(InstallResult.Installed))]
    [InlineData(3010, nameof(InstallResult.InstalledNeedsReboot))]
    [InlineData(1641, nameof(InstallResult.InstalledNeedsReboot))]
    [InlineData(1602, nameof(InstallResult.Cancelled))]
    [InlineData(1618, nameof(InstallResult.AnotherInstallRunning))]
    [InlineData(1603, nameof(InstallResult.Failed))]
    [InlineData(-1, nameof(InstallResult.Failed))]
    public void EveryExitCode_HasAnOutcome(int code, string expected) =>
        MsiInstaller.ResultOf(code).ToString().ShouldBe(expected);
}
