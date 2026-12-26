using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace OtakKvm.App.Updates;

internal enum InstallResult
{
    Installed,
    InstalledNeedsReboot,

    /// <summary>The user said no to Windows' question or cancelled the installer.</summary>
    Cancelled,

    /// <summary>Another installation is running.</summary>
    AnotherInstallRunning,

    Failed,
}

/// <summary>
/// Runs an MSI with Windows Installer as administrator (#86). The Service and
/// the App come in one per-machine MSI, so Windows asks the user once (UAC).
/// </summary>
internal static class MsiInstaller
{
    private const int UacDeclined = 1223;   // ERROR_CANCELLED

    private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>Install and wait for the end.</summary>
    public static async Task<(InstallResult Result, int Code)> InstallAsync(string msi)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                Arguments = Arguments(msi, StartsAtSignIn()),
                UseShellExecute = true,
                Verb = "runas",
            }) ?? throw new InvalidOperationException("msiexec did not start.");
            await process.WaitForExitAsync();
            return (ResultOf(process.ExitCode), process.ExitCode);
        }
        catch (Win32Exception ex)
        {
            return (ex.NativeErrorCode == UacDeclined ? InstallResult.Cancelled : InstallResult.Failed, ex.NativeErrorCode);
        }
    }

    /// <summary>
    /// Progress and errors only (<c>/qb</c>). The MSI does not remember
    /// <c>AUTOSTART=0</c>, so an update has to pass it again (#39).
    /// </summary>
    internal static string Arguments(string msi, bool startsAtSignIn) =>
        $"/i \"{msi}\" /qb /norestart" + (startsAtSignIn ? string.Empty : " AUTOSTART=0");

    internal static InstallResult ResultOf(int exitCode) => exitCode switch
    {
        0 => InstallResult.Installed,
        1641 or 3010 => InstallResult.InstalledNeedsReboot,
        1602 => InstallResult.Cancelled,
        1618 => InstallResult.AnotherInstallRunning,
        _ => InstallResult.Failed,
    };

    private static bool StartsAtSignIn()
    {
        using var run = Registry.LocalMachine.OpenSubKey(RunKey);
        return run?.GetValue("otak-kvm") is not null;
    }
}
