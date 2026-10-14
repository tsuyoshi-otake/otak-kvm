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

    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "--autostart" }, false)]
    [InlineData(new[] { "--replaces-running" }, true)]
    [InlineData(new[] { "--Replaces-Running", "--autostart" }, true)]
    public void InstanceWait_WaitsOnlyForAHandOffFromTheReplacedTray(string[] args, bool waits)
    {
        AppLaunch.InstanceWait(args).ShouldBe(waits ? AppLaunch.HandOffWait : TimeSpan.Zero);
        AppLaunch.HandOffWait.ShouldBeGreaterThan(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(true, nameof(LaunchAction.ShowWindow))]
    [InlineData(false, nameof(LaunchAction.TrayOnly))]
    public void RelaunchArguments_HandOffAndKeepWhetherTheWindowWasOpen(bool showWindow, string expected)
    {
        var args = AppLaunch.RelaunchArguments(showWindow);

        args[0].ShouldBe(AppLaunch.ReplacesRunningArgument);
        args.Contains(AppLaunch.AutostartArgument).ShouldBe(!showWindow);
        AppLaunch.InstanceWait(args).ShouldBe(AppLaunch.HandOffWait);
        AppLaunch.Decide(args, isFirstInstance: true).ToString().ShouldBe(expected);
    }

    [Fact]
    public void TryAcquireInstance_TakesAFreeMutexAtOnce()
    {
        using var mutex = new Mutex(initiallyOwned: false, TestMutexName());

        AppLaunch.TryAcquireInstance(mutex, TimeSpan.Zero).ShouldBeTrue();
        mutex.ReleaseMutex();
    }

    [Fact]
    public void TryAcquireInstance_WithoutAWait_GivesUpOnAHeldMutex()
    {
        var name = TestMutexName();
        using var holder = new Holder(name);
        using var mutex = new Mutex(initiallyOwned: false, name);

        AppLaunch.TryAcquireInstance(mutex, TimeSpan.Zero).ShouldBeFalse();
    }

    [Fact]
    public void TryAcquireInstance_WaitsForTheReplacedInstanceToRelease()
    {
        var name = TestMutexName();
        using var holder = new Holder(name);
        using var mutex = new Mutex(initiallyOwned: false, name);
        holder.ReleaseAfter(TimeSpan.FromMilliseconds(200));

        AppLaunch.TryAcquireInstance(mutex, TimeSpan.FromSeconds(10)).ShouldBeTrue();
        mutex.ReleaseMutex();
    }

    [Fact]
    public void TryAcquireInstance_CountsAMutexAbandonedByADeadInstance()
    {
        var name = TestMutexName();
        using var holder = new Holder(name);
        using var mutex = new Mutex(initiallyOwned: false, name);
        holder.ExitWithoutReleasing();

        AppLaunch.TryAcquireInstance(mutex, TimeSpan.FromSeconds(10)).ShouldBeTrue();
        mutex.ReleaseMutex();
    }

    [Fact]
    public void TryAcquireInstance_GivesUpWhenTheWaitRunsOut()
    {
        var name = TestMutexName();
        using var holder = new Holder(name);
        using var mutex = new Mutex(initiallyOwned: false, name);

        AppLaunch.TryAcquireInstance(mutex, TimeSpan.FromMilliseconds(100)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(@"C:\Program Files\otak-kvm\App\otak-kvm.exe", "otak-kvm", true)]
    [InlineData(@"C:\Program Files\otak-kvm\App\OTAK-KVM.EXE", "otak-kvm", true)]
    [InlineData(@"C:\Program Files\dotnet\dotnet.exe", "otak-kvm", false)]
    [InlineData(@"C:\x\otak-kvm.dll", "otak-kvm", false)]
    [InlineData(@"C:\x\testhost.exe", "otak-kvm", false)]
    [InlineData(null, "otak-kvm", false)]
    [InlineData("", "otak-kvm", false)]
    [InlineData(@"C:\x\otak-kvm.exe", null, false)]
    public void IsAppHost_OnlyForThisAppsOwnExe(string? processPath, string? assemblyName, bool expected)
    {
        AppLaunch.IsAppHost(processPath, assemblyName).ShouldBe(expected);
    }

    [Fact]
    public void TheAppAssembly_IsNamedLikeItsExe()
    {
        // IsAppHost compares the process image with this name + ".exe".
        typeof(App).Assembly.GetName().Name.ShouldBe("otak-kvm");
    }

    [Fact]
    public void TryStartReplacement_UnderAnotherHost_StartsNothingAndLogsOnce()
    {
        var logDir = Path.Combine(Path.GetTempPath(), "otak-kvm-app-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using (AppErrorLog.UseDirectory(logDir))
            {
                // The test host is not otak-kvm.exe.
                AppLaunch.TryStartReplacement(showWindow: false).ShouldBeFalse();
            }

            var log = File.ReadAllText(Directory.GetFiles(logDir).ShouldHaveSingleItem());
            log.ShouldContain("relaunch after update");
            log.ShouldNotContain(Path.GetDirectoryName(Environment.ProcessPath)!);
        }
        finally
        {
            if (Directory.Exists(logDir))
            {
                Directory.Delete(logDir, recursive: true);
            }
        }
    }

    [Fact]
    public void AnInstall_StopsAndStartsTheService_WhichArmsTheTraysVersionCheck()
    {
        // InstalledVersionWatch checks on a new Service connection (#50);
        // an upgrade makes one only because the MSI bounces the Service.
        var wxs = XDocument.Load(Path.Combine(RepositoryRoot(), "build", "installer", "Product.wxs"));

        var control = wxs.Descendants(Wix + "ServiceControl").ShouldHaveSingleItem();
        control.Attribute("Stop")!.Value.ShouldBe("both");
        control.Attribute("Start")!.Value.ShouldBe("install");
    }

    private static string TestMutexName() => @"Local\otak-kvm-test-" + Guid.NewGuid().ToString("N");

    /// <summary>Owns a named mutex on its own thread, as another instance would.</summary>
    private sealed class Holder : IDisposable
    {
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _owned = new();
        private readonly ManualResetEventSlim _release = new();
        private volatile bool _abandon;

        public Holder(string name)
        {
            _thread = new Thread(() =>
            {
                using var mutex = new Mutex(initiallyOwned: false, name);
                mutex.WaitOne();
                _owned.Set();
                _release.Wait(TimeSpan.FromSeconds(30));
                if (!_abandon)
                {
                    mutex.ReleaseMutex();
                }
            })
            { IsBackground = true };
            _thread.Start();
            _owned.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        }

        public void ReleaseAfter(TimeSpan delay) =>
            _ = Task.Delay(delay).ContinueWith(_ => _release.Set(), TaskScheduler.Default);

        public void ExitWithoutReleasing()
        {
            _abandon = true;
            _release.Set();
            _thread.Join(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        }

        public void Dispose()
        {
            _release.Set();
            _thread.Join(TimeSpan.FromSeconds(10));
            _owned.Dispose();
            _release.Dispose();
        }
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
