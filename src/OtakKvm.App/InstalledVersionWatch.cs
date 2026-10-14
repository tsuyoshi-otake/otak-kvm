using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OtakKvm.App;

/// <summary>
/// Notices that an installer replaced this app's files while it was running
/// (#50). Restart Manager does not restart the tray when the install runs
/// elevated or silent: its conductor is not the tray's user (Application
/// event 10010, "Application SID does not match Conductor SID"), and it did
/// not close the tray either, so the old build kept running over new files.
/// <para>
/// Every install stops and starts the Service (<c>ServiceControl
/// Stop="both"</c> in Product.wxs), so each new Service connection arms one
/// check. The check waits while a Windows Installer transaction is running
/// (the files are in place before the Service starts, but the transaction
/// can still roll back), then compares the informational version of the
/// app's own dll on disk with the one read when this process started. The
/// same reader gives both values, so a fresh process never sees a difference
/// and cannot relaunch in a loop; and a process relaunches at most once.
/// </para>
/// </summary>
internal sealed class InstalledVersionWatch
{
    /// <summary>Held by Windows Installer while it executes an installation.</summary>
    internal const string InstallerMutexName = @"Global\_MSIExecute";

    private readonly Func<string?> _readInstalledVersion;
    private readonly Func<bool> _isInstallerBusy;
    private readonly string? _startupVersion;
    private bool _checkPending;
    private bool _relaunchRequested;

    public InstalledVersionWatch(Func<string?> readInstalledVersion, Func<bool> isInstallerBusy)
    {
        _readInstalledVersion = readInstalledVersion;
        _isInstallerBusy = isInstallerBusy;
        _startupVersion = readInstalledVersion();
    }

    /// <summary>The watch for this process: its own assembly file and the installer mutex.</summary>
    public static InstalledVersionWatch ForThisApp() =>
        new(() => ReadInformationalVersion(typeof(InstalledVersionWatch).Assembly.Location),
            () => NamedMutexExists(InstallerMutexName));

    /// <summary>The Service answered on a new connection: check on the next <see cref="ShouldRelaunch"/>.</summary>
    public void ServiceConnected() => _checkPending = true;

    /// <summary>
    /// Called on each tray poll. True once, when the build on disk is no
    /// longer the one this process started from and no installation is
    /// running; the caller then starts the new build and exits.
    /// </summary>
    public bool ShouldRelaunch()
    {
        if (!_checkPending || _relaunchRequested)
        {
            return false;
        }

        if (_isInstallerBusy())
        {
            // Still pending: asked again on the next poll.
            return false;
        }

        _checkPending = false;
        var installed = _readInstalledVersion();
        if (_startupVersion is null
            || installed is null
            || string.Equals(_startupVersion, installed, StringComparison.Ordinal))
        {
            // Unreadable (mid-uninstall, a missing file) is not an update.
            return false;
        }

        _relaunchRequested = true;
        return true;
    }

    /// <summary>
    /// The informational version (X.Y.Z+commit) in the metadata of the
    /// assembly file at <paramref name="path"/>, or null when there is none
    /// to read.
    /// <para>
    /// It reads the file itself. <c>FileVersionInfo</c> goes through the OS
    /// loader, which answers from the module this process already loaded from
    /// that path, so it never sees the build an installer put in its place
    /// (#50: the first real-machine run of this watch did not relaunch).
    /// </para>
    /// </summary>
    internal static string? ReadInformationalVersion(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var image = new PEReader(stream);
            if (!image.HasMetadata)
            {
                return null;
            }

            var metadata = image.GetMetadataReader();
            if (!metadata.IsAssembly)
            {
                return null;
            }

            foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attribute = metadata.GetCustomAttribute(handle);
                if (!IsInformationalVersionAttribute(metadata, attribute.Constructor))
                {
                    continue;
                }

                // Custom attribute blob: prolog 0x0001, then the constructor's string.
                var blob = metadata.GetBlobReader(attribute.Value);
                if (blob.ReadUInt16() != 1)
                {
                    return null;
                }

                var version = blob.ReadSerializedString();
                return string.IsNullOrWhiteSpace(version) ? null : version;
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            // A file mid-replacement or not an assembly is not an update.
            return null;
        }
    }

    private static bool IsInformationalVersionAttribute(MetadataReader metadata, EntityHandle constructor)
    {
        if (constructor.Kind != HandleKind.MemberReference)
        {
            return false;
        }

        var parent = metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent;
        if (parent.Kind != HandleKind.TypeReference)
        {
            return false;
        }

        var type = metadata.GetTypeReference((TypeReferenceHandle)parent);
        return metadata.StringComparer.Equals(type.Namespace, "System.Reflection")
            && metadata.StringComparer.Equals(type.Name, "AssemblyInformationalVersionAttribute");
    }

    /// <summary>
    /// True when a mutex named <paramref name="name"/> exists, including one
    /// this user may not open (access denied still means it exists).
    /// </summary>
    internal static bool NamedMutexExists(string name)
    {
        using var handle = OpenMutex(Synchronize, false, name);
        if (!handle.IsInvalid)
        {
            return true;
        }

        return Marshal.GetLastPInvokeError() == ErrorAccessDenied;
    }

    private const uint Synchronize = 0x00100000;
    private const int ErrorAccessDenied = 5;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "OpenMutexW")]
    private static extern SafeWaitHandle OpenMutex(uint dwDesiredAccess, bool bInheritHandle, string lpName);
}
