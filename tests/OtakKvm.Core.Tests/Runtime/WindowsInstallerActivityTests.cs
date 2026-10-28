using System.Runtime.InteropServices;
using OtakKvm.Core.Runtime;

namespace OtakKvm.Core.Tests.Runtime;

/// <summary>
/// Whether Windows Installer runs is whether its execute mutex exists, also
/// when this process may not open it.
/// </summary>
public sealed class WindowsInstallerActivityTests
{
    [Fact]
    public void NamedMutexExists_WhileTheMutexExists()
    {
        var name = @"Local\otak-kvm-test-" + Guid.NewGuid().ToString("N");
        WindowsInstallerActivity.NamedMutexExists(name).ShouldBeFalse();

        using (new Mutex(initiallyOwned: false, name))
        {
            WindowsInstallerActivity.NamedMutexExists(name).ShouldBeTrue();
        }

        WindowsInstallerActivity.NamedMutexExists(name).ShouldBeFalse();
    }

    [Fact]
    public void NamedMutexExists_WhenThisUserMayNotOpenIt()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Creates a mutex with a Windows security descriptor.");

        // Windows Installer's mutex need not admit the signed-in user;
        // access denied still means an installation is running.
        var name = @"Local\otak-kvm-test-" + Guid.NewGuid().ToString("N");
        using var denied = CreateMutexNobodyMayOpen(name);

        WindowsInstallerActivity.NamedMutexExists(name).ShouldBeTrue();
    }

    [Fact]
    public void TheMutex_IsWindowsInstallersExecuteMutex()
    {
        WindowsInstallerActivity.ExecuteMutexName.ShouldBe(@"Global\_MSIExecute");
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
