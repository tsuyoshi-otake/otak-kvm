using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace OtakKvm.App.Tests;

/// <summary>
/// When the tray replaces itself with a newly installed build (#50): only
/// after a Service connection, only once no installation is running, only
/// when the informational version on disk differs from the one at start, and at
/// most once per process.
/// </summary>
public sealed class InstalledVersionWatchTests
{
    private sealed class Disk(string? version)
    {
        public string? Version { get; set; } = version;
        public int Reads { get; private set; }

        public string? Read()
        {
            Reads++;
            return Version;
        }
    }

    private sealed class Installer
    {
        public bool Busy { get; set; }
    }

    private static (InstalledVersionWatch Watch, Disk Disk, Installer Installer) NewWatch(string? startupVersion = "0.1.9+aaa")
    {
        var disk = new Disk(startupVersion);
        var installer = new Installer();
        return (new InstalledVersionWatch(disk.Read, () => installer.Busy), disk, installer);
    }

    [Fact]
    public void Relaunches_WhenTheVersionOnDiskChanged_AfterAServiceConnection()
    {
        var (watch, disk, _) = NewWatch();
        disk.Version = "0.1.10+bbb";

        watch.ServiceConnected();

        watch.ShouldRelaunch().ShouldBeTrue();
    }

    [Fact]
    public void ChecksNothing_BeforeAServiceConnection()
    {
        var (watch, disk, _) = NewWatch();
        disk.Version = "0.1.10+bbb";
        var readsAtStart = disk.Reads;

        watch.ShouldRelaunch().ShouldBeFalse();
        watch.ShouldRelaunch().ShouldBeFalse();

        disk.Reads.ShouldBe(readsAtStart);
    }

    [Fact]
    public void DoesNotRelaunch_WhenTheVersionOnDiskIsUnchanged()
    {
        var (watch, _, _) = NewWatch();

        watch.ServiceConnected();

        watch.ShouldRelaunch().ShouldBeFalse();
    }

    [Fact]
    public void SameVersionWithAnotherCommit_IsANewBuild()
    {
        // MajorUpgrade allows the same version again; the commit tells the builds apart.
        var (watch, disk, _) = NewWatch("0.1.10+aaa");
        disk.Version = "0.1.10+bbb";

        watch.ServiceConnected();

        watch.ShouldRelaunch().ShouldBeTrue();
    }

    [Fact]
    public void OneConnection_ArmsOneCheck()
    {
        var (watch, disk, _) = NewWatch();
        watch.ServiceConnected();
        watch.ShouldRelaunch().ShouldBeFalse();

        // Changed after the check: nothing until the Service connects again.
        disk.Version = "0.1.10+bbb";
        watch.ShouldRelaunch().ShouldBeFalse();

        watch.ServiceConnected();
        watch.ShouldRelaunch().ShouldBeTrue();
    }

    [Fact]
    public void WaitsWhileAnInstallationRuns_ThenRelaunches()
    {
        var (watch, disk, installer) = NewWatch();
        disk.Version = "0.1.10+bbb";
        installer.Busy = true;
        watch.ServiceConnected();
        var readsBefore = disk.Reads;

        watch.ShouldRelaunch().ShouldBeFalse();
        watch.ShouldRelaunch().ShouldBeFalse();
        disk.Reads.ShouldBe(readsBefore);

        installer.Busy = false;
        watch.ShouldRelaunch().ShouldBeTrue();
    }

    [Fact]
    public void RelaunchesAtMostOncePerProcess()
    {
        var (watch, disk, _) = NewWatch();
        disk.Version = "0.1.10+bbb";
        watch.ServiceConnected();
        watch.ShouldRelaunch().ShouldBeTrue();

        // The start failed and the process kept running: never again.
        disk.Version = "0.1.11+ccc";
        watch.ServiceConnected();
        watch.ShouldRelaunch().ShouldBeFalse();
    }

    [Theory]
    [InlineData(null, "0.1.10+bbb")]
    [InlineData("0.1.9+aaa", null)]
    public void DoesNotRelaunch_WhenAVersionIsUnreadable(string? atStart, string? now)
    {
        var (watch, disk, _) = NewWatch(atStart);
        disk.Version = now;

        watch.ServiceConnected();

        watch.ShouldRelaunch().ShouldBeFalse();
    }

    [Fact]
    public void TheVersionReadFromDisk_IsTheRunningInformationalVersion()
    {
        // The watch compares disk with disk, but a relaunched process must
        // read the same value its build carries, or the About page and the
        // check would disagree about which build runs.
        var assembly = typeof(InstalledVersionWatch).Assembly;

        InstalledVersionWatch.ReadInformationalVersion(assembly.Location).ShouldBe(InformationalVersionOf(assembly));
    }

    [Fact]
    public void ReadsTheBuildAnInstallerPutInPlace_NotTheOneThisProcessLoaded()
    {
        // #50: the first real-machine run did not relaunch. FileVersionInfo
        // answered from the module this process had loaded from the path,
        // so the build an installer wrote there was never seen.
        // The loaded build is not a copy of the App: a second assembly named
        // otak-kvm in the process makes WPF look up /otak-kvm;component/
        // XAML in the copy, and a view test running alongside failed with
        // "does not have a resource identified by the URI" (PR #51 CI).
        var dir = Path.Combine(Path.GetTempPath(), "otak-kvm-app-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, "installed.dll");
        var loadedBuild = typeof(ShouldAssertException).Assembly;
        var newBuild = typeof(FactAttribute).Assembly;
        InformationalVersionOf(newBuild).ShouldNotBe(InformationalVersionOf(loadedBuild));
        File.Copy(loadedBuild.Location, target);
        string? fromLoader = null;
        string? fromFile = null;
        WeakReference? context = null;
        try
        {
            context = RunWhileLoaded(target, () =>
            {
                // What Windows Installer does with a file in use: move it
                // aside and write the new one at the same path.
                File.Move(target, target + ".old");
                File.Copy(newBuild.Location, target);
                fromLoader = FileVersionInfo.GetVersionInfo(target).ProductVersion;
                fromFile = InstalledVersionWatch.ReadInformationalVersion(target);
            });
        }
        finally
        {
            DeleteAfterUnload(context, dir);
        }

        // The premise: the loader still answered with the loaded build.
        fromLoader.ShouldBe(InformationalVersionOf(loadedBuild));
        fromFile.ShouldBe(InformationalVersionOf(newBuild));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ReadInformationalVersion_WithoutAPath_IsNull(string? path)
    {
        InstalledVersionWatch.ReadInformationalVersion(path).ShouldBeNull();
    }

    [Fact]
    public void ReadInformationalVersion_OfAMissingFile_IsNull()
    {
        var missing = Path.Combine(Path.GetTempPath(), "otak-kvm-app-tests", Guid.NewGuid().ToString("N"), "otak-kvm.dll");

        InstalledVersionWatch.ReadInformationalVersion(missing).ShouldBeNull();
    }

    [Fact]
    public void ReadInformationalVersion_OfAFileThatIsNotAnAssembly_IsNull()
    {
        var dir = Path.Combine(Path.GetTempPath(), "otak-kvm-app-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var text = Path.Combine(dir, "otak-kvm.dll");
            File.WriteAllText(text, "not an image");

            InstalledVersionWatch.ReadInformationalVersion(text).ShouldBeNull();
            InstalledVersionWatch.ReadInformationalVersion(Path.Combine(Environment.SystemDirectory, "kernel32.dll")).ShouldBeNull();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void NamedMutexExists_WhileTheMutexExists()
    {
        var name = @"Local\otak-kvm-test-" + Guid.NewGuid().ToString("N");
        InstalledVersionWatch.NamedMutexExists(name).ShouldBeFalse();

        using (new Mutex(initiallyOwned: false, name))
        {
            InstalledVersionWatch.NamedMutexExists(name).ShouldBeTrue();
        }

        InstalledVersionWatch.NamedMutexExists(name).ShouldBeFalse();
    }

    [Fact]
    public void NamedMutexExists_WhenThisUserMayNotOpenIt()
    {
        // Windows Installer's mutex need not admit the signed-in user;
        // access denied still means an installation is running.
        var name = @"Local\otak-kvm-test-" + Guid.NewGuid().ToString("N");
        using var denied = CreateMutexNobodyMayOpen(name);

        InstalledVersionWatch.NamedMutexExists(name).ShouldBeTrue();
    }

    [Fact]
    public void TheInstallerMutex_IsWindowsInstallersExecuteMutex()
    {
        InstalledVersionWatch.InstallerMutexName.ShouldBe(@"Global\_MSIExecute");
    }

    private static string InformationalVersionOf(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    // Loads path into its own collectible context, runs whileLoaded and
    // starts the unload. Not inlined, so nothing keeps the context alive
    // once it returns and the collection below can unmap the file.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunWhileLoaded(string path, Action whileLoaded)
    {
        var context = new AssemblyLoadContext("installed-build", isCollectible: true);
        try
        {
            context.LoadFromAssemblyPath(path);
            whileLoaded();
        }
        finally
        {
            context.Unload();
        }

        return new WeakReference(context);
    }

    private static void DeleteAfterUnload(WeakReference? context, string dir)
    {
        // The moved-aside file stays mapped until the context is collected.
        for (var i = 0; context is { IsAlive: true } && i < 10; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left in the test temp folder; it is not part of what is tested.
        }
    }

    private static Microsoft.Win32.SafeHandles.SafeWaitHandle CreateMutexNobodyMayOpen(string name)
    {
        // "D:" is an empty DACL: no access for anyone, the creator included.
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor("D:", 1, out var descriptor, IntPtr.Zero))
        {
            throw new InvalidOperationException("descriptor", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
        }

        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = descriptor,
                InheritHandle = false,
            };
            var handle = CreateMutex(ref attributes, false, name);
            if (handle.IsInvalid)
            {
                throw new InvalidOperationException("mutex", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
            }

            return handle;
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public bool InheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW")]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string stringSecurityDescriptor, uint revision, out IntPtr securityDescriptor, IntPtr securityDescriptorSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateMutexW")]
    private static extern Microsoft.Win32.SafeHandles.SafeWaitHandle CreateMutex(ref SecurityAttributes attributes, bool initialOwner, string name);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
