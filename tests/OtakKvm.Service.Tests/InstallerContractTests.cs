using System.Xml.Linq;
using OtakKvm.Service.SessionAgent;

namespace OtakKvm.Service.Tests;

/// <summary>
/// What the MSI (build/installer/Product.wxs) promises about the Service and
/// its data (#39): SCM restarts the service after a stop with an error exit
/// code (what <see cref="LauncherFaultExitCode"/> produces), and uninstall
/// removes the data root the Service writes to, as SYSTEM at commit, never
/// during a major upgrade and never with KEEPDATA=1. It also says that the
/// .NET runtime is missing before it copies a file (#79).
/// </summary>
public sealed class InstallerContractTests
{
    private static readonly XNamespace Wix = "http://wixtoolset.org/schemas/v4/wxs";
    private static readonly XNamespace Util = "http://wixtoolset.org/schemas/v4/wxs/util";

    private static readonly XNamespace NetFx = "http://wixtoolset.org/schemas/v4/wxs/netfx";

    private static readonly Lazy<XDocument> Product = new(() =>
        XDocument.Load(Path.Combine(RepositoryRoot(), "build", "installer", "Product.wxs")));

    [Fact]
    public void TheService_IsRestartedAfterAStopWithAnErrorExitCode()
    {
        var wxs = Product.Value;
        var install = wxs.Descendants(Wix + "ServiceInstall").ShouldHaveSingleItem();
        var recovery = install.Elements(Util + "ServiceConfig").ShouldHaveSingleItem();
        recovery.Attribute("FirstFailureActionType")!.Value.ShouldBe("restart");
        LauncherFaultExitCode.ExceptionInService.ShouldNotBe(0);
        SharedFrameworkMonitor.RuntimeRemovedExitCode.ShouldNotBe(0);

        // MsiServiceConfig is documented as not working (WIX1149): sc.exe
        // sets the non-crash failure flag instead, on every install and repair.
        install.Elements(Wix + "ServiceConfig").ShouldBeEmpty();
        var service = install.Attribute("Name")!.Value;
        var command = wxs.Descendants(Wix + "SetProperty").Single(p => (string?)p.Attribute("Id") == "SetServiceFailureFlag");
        command.Attribute("Value")!.Value.ShouldBe($"\"[System64Folder]sc.exe\" failureflag {service} 1");
        command.Attribute("Sequence")!.Value.ShouldBe("execute");

        var action = wxs.Descendants(Wix + "CustomAction").Single(a => (string?)a.Attribute("Id") == "SetServiceFailureFlag");
        action.Attribute("BinaryRef")!.Value.ShouldBe("Wix4UtilCA_X64");
        action.Attribute("DllEntry")!.Value.ShouldBe("WixQuietExec");
        action.Attribute("Execute")!.Value.ShouldBe("deferred");
        action.Attribute("Impersonate")!.Value.ShouldBe("no");
        action.Attribute("Return")!.Value.ShouldBe("check");

        var scheduled = wxs.Descendants(Wix + "Custom").Single(c => (string?)c.Attribute("Action") == "SetServiceFailureFlag");
        scheduled.Parent!.Name.ShouldBe(Wix + "InstallExecuteSequence");
        scheduled.Attribute("After")!.Value.ShouldBe("InstallServices");
        scheduled.Attribute("Condition")!.Value.ShouldBe("NOT REMOVE~=\"ALL\"");

        // The development install script sets the same flag.
        File.ReadAllText(Path.Combine(RepositoryRoot(), "build", "installer", "install-service.ps1"))
            .ShouldContain("sc.exe failureflag $ServiceName 1");
    }

    [Fact]
    public void Uninstall_RemovesTheServicesDataRoot_AsSystemAtCommit_UnlessUpgradingOrKept()
    {
        var wxs = Product.Value;
        var action = wxs.Descendants(Wix + "CustomAction").Single(a => (string?)a.Attribute("Id") == "RemoveDataFolder");
        action.Attribute("BinaryRef")!.Value.ShouldBe("Wix4UtilCA_X64");
        action.Attribute("DllEntry")!.Value.ShouldBe("WixQuietExec");
        action.Attribute("Execute")!.Value.ShouldBe("commit");
        action.Attribute("Impersonate")!.Value.ShouldBe("no");
        action.Attribute("Return")!.Value.ShouldBe("ignore");

        // The folder the Service keeps its data in (logs' parent), named
        // without a trailing backslash: with one, rd follows the folder if it
        // is a junction and empties the target.
        var dataRoot = Path.GetFileName(Path.GetDirectoryName(DiagnosticsLogging.DefaultLogDirectory))!;
        var dataFolder = wxs.Descendants(Wix + "Directory").Single(d => (string?)d.Attribute("Id") == "DataFolder");
        dataFolder.Attribute("Name")!.Value.ShouldBe(dataRoot);
        dataFolder.Parent!.Attribute("Id")!.Value.ShouldBe("CommonAppDataFolder");
        var command = wxs.Descendants(Wix + "SetProperty").Single(p => (string?)p.Attribute("Id") == "RemoveDataFolder");
        command.Attribute("Value")!.Value.ShouldBe($"\"[System64Folder]cmd.exe\" /d /c rd /s /q \"[CommonAppDataFolder]{dataRoot}\"");
        command.Attribute("Sequence")!.Value.ShouldBe("execute");

        var scheduled = wxs.Descendants(Wix + "Custom").Single(c => (string?)c.Attribute("Action") == "RemoveDataFolder");
        scheduled.Parent!.Name.ShouldBe(Wix + "InstallExecuteSequence");
        scheduled.Attribute("Before")!.Value.ShouldBe("InstallFinalize");
        scheduled.Attribute("Condition")!.Value.ShouldBe("REMOVE~=\"ALL\" AND NOT UPGRADINGPRODUCTCODE AND KEEPDATA<>\"1\"");

        var keep = wxs.Descendants(Wix + "Property").Single(p => (string?)p.Attribute("Id") == "KEEPDATA");
        keep.Attribute("Secure")!.Value.ShouldBe("yes");
        keep.Attribute("Value").ShouldBeNull();
    }

    [Fact]
    public void AMissingRuntime_StopsAnInstallWithADownloadLink_AndNeverAnUninstall()
    {
        var wxs = Product.Value;
        var project = XDocument.Load(Path.Combine(RepositoryRoot(), "src", "OtakKvm.App", "OtakKvm.App.csproj"));
        var framework = project.Descendants("TargetFramework").Single().Value;
        var version = framework["net".Length..framework.IndexOf('-', StringComparison.Ordinal)];

        // What the published App asks its host for (WindowsDesktop brings
        // NETCore.App, all the Service needs).
        var check = wxs.Descendants(NetFx + "DotNetCompatibilityCheck").ShouldHaveSingleItem();
        check.Attribute("RuntimeType")!.Value.ShouldBe("desktop");
        check.Attribute("Platform")!.Value.ShouldBe("x64");
        check.Attribute("Version")!.Value.ShouldBe($"{version}.0");
        check.Attribute("RollForward")!.Value.ShouldBe("minor");

        var launch = wxs.Descendants(Wix + "Launch").ShouldHaveSingleItem();
        launch.Attribute("Condition")!.Value.ShouldBe($"Installed OR {check.Attribute("Property")!.Value}=\"0\"");
        var message = launch.Attribute("Message")!.Value;
        message.ShouldContain($".NET {version.Split('.')[0]} Desktop Runtime (x64)");
        message.ShouldContain($"https://dotnet.microsoft.com/download/dotnet/{version}");

        // The check itself may fail, and its action then ends the run: it
        // must not run at all once the product is installed.
        var scheduled = wxs.Descendants(Wix + "Custom")
            .Where(c => (string?)c.Attribute("Action") == "override Wix4NetFxDotNetCompatibilityCheck_X64")
            .ToList();
        scheduled.Select(c => c.Parent!.Name.LocalName).ShouldBe(["InstallUISequence", "InstallExecuteSequence"], ignoreOrder: true);
        scheduled.ShouldAllBe(c =>
            (string?)c.Attribute("Before") == "LaunchConditions" && (string?)c.Attribute("Condition") == "NOT Installed");
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "otak-kvm.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException(
            $"otak-kvm.sln not found above {AppContext.BaseDirectory}; run the tests from a repository checkout.");
    }
}
