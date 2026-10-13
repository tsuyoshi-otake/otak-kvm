using System.IO;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace OtakKvm.App.Tests;

/// <summary>
/// How a launch of the tray app is handled (#39): the Run entry and the
/// restart after an update pass <see cref="AppLaunch.AutostartArgument"/>
/// and get the tray icon only; a launch by the user shows the window; a
/// second instance either brings the first one's window forward (user) or
/// exits quietly (automatic start).
/// </summary>
public sealed class AppLaunchTests
{
    private static readonly XNamespace Wix = "http://wixtoolset.org/schemas/v4/wxs";

    [Theory]
    [InlineData(new string[0], true, nameof(LaunchAction.ShowWindow))]
    [InlineData(new[] { "--autostart" }, true, nameof(LaunchAction.TrayOnly))]
    [InlineData(new string[0], false, nameof(LaunchAction.ShowRunningInstance))]
    [InlineData(new[] { "--autostart" }, false, nameof(LaunchAction.Exit))]
    [InlineData(new[] { "--AutoStart" }, true, nameof(LaunchAction.TrayOnly))]
    [InlineData(new[] { "--unknown", "--autostart" }, true, nameof(LaunchAction.TrayOnly))]
    [InlineData(new[] { "--unknown" }, true, nameof(LaunchAction.ShowWindow))]
    [InlineData(new[] { "autostart" }, true, nameof(LaunchAction.ShowWindow))]
    [InlineData(new[] { "--unknown" }, false, nameof(LaunchAction.ShowRunningInstance))]
    public void Decide_FollowsHowAndWhereTheAppWasStarted(string[] args, bool isFirstInstance, string expected)
    {
        AppLaunch.Decide(args, isFirstInstance).ToString().ShouldBe(expected);
    }

    [Fact]
    public void RegisterForRestartAfterUpdate_RegistersTheAutostartCommandLineForUpdatesOnly()
    {
        var logDir = Path.Combine(Path.GetTempPath(), "otak-kvm-app-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using (AppErrorLog.UseDirectory(logDir))
            {
                AppLaunch.RegisterForRestartAfterUpdate();
            }

            // A successful registration is not an error.
            Directory.Exists(logDir).ShouldBeFalse();

            var buffer = new char[1024];
            var size = (uint)buffer.Length;
            GetApplicationRestartSettings(GetCurrentProcess(), buffer, ref size, out var flags).ShouldBe(0);

            new string(buffer, 0, (int)size).TrimEnd('\0').ShouldBe(AppLaunch.AutostartArgument);
            // RESTART_NO_CRASH | RESTART_NO_HANG | RESTART_NO_REBOOT, and not
            // RESTART_NO_PATCH: only an installer replacing files restarts it.
            flags.ShouldBe(1u | 2u | 8u);
        }
        finally
        {
            UnregisterApplicationRestart();
            if (Directory.Exists(logDir))
            {
                Directory.Delete(logDir, recursive: true);
            }
        }
    }

    [Fact]
    public void TheMsiRunEntry_StartsThisExeWithTheAutostartArgument()
    {
        var wxs = XDocument.Load(Path.Combine(RepositoryRoot(), "build", "installer", "Product.wxs"));

        var component = wxs.Descendants(Wix + "Component").Single(c => (string?)c.Attribute("Id") == "AppAutostart");
        component.Attribute("Condition")!.Value.ShouldBe("AUTOSTART = \"1\"");
        component.Parent!.Attribute("Directory")!.Value.ShouldBe("AppFolder");

        var run = component.Elements(Wix + "RegistryValue").ShouldHaveSingleItem();
        run.Attribute("Root")!.Value.ShouldBe("HKLM");
        run.Attribute("Key")!.Value.ShouldBe(@"Software\Microsoft\Windows\CurrentVersion\Run");
        run.Attribute("Type")!.Value.ShouldBe("string");
        var exe = typeof(App).Assembly.GetName().Name + ".exe";
        run.Attribute("Value")!.Value.ShouldBe($"\"[AppFolder]{exe}\" {AppLaunch.AutostartArgument}");

        var autostart = wxs.Descendants(Wix + "Property").Single(p => (string?)p.Attribute("Id") == "AUTOSTART");
        autostart.Attribute("Value")!.Value.ShouldBe("1");
        autostart.Attribute("Secure")!.Value.ShouldBe("yes");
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

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationRestartSettings(IntPtr hProcess, [Out] char[] pwzCommandline, ref uint pcchSize, out uint pdwFlags);

    [DllImport("kernel32.dll")]
    private static extern int UnregisterApplicationRestart();
}
