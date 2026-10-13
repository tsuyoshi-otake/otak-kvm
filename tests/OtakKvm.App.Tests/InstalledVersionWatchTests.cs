using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace OtakKvm.App.Tests;

/// <summary>
/// When the tray replaces itself with a newly installed build (#50): only
/// after a Service connection, only once no installation is running, only
/// when the product version on disk differs from the one at start, and at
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
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

        InstalledVersionWatch.ReadProductVersion(assembly.Location).ShouldBe(informational);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ReadProductVersion_WithoutAPath_IsNull(string? path)
    {
        InstalledVersionWatch.ReadProductVersion(path).ShouldBeNull();
    }

    [Fact]
    public void ReadProductVersion_OfAMissingFile_IsNull()
    {
        var missing = Path.Combine(Path.GetTempPath(), "otak-kvm-app-tests", Guid.NewGuid().ToString("N"), "otak-kvm.dll");

        InstalledVersionWatch.ReadProductVersion(missing).ShouldBeNull();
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
