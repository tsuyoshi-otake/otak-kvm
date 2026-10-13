using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace OtakKvm.Service;

/// <summary>
/// Where a file received from a peer goes, and as whom it is written: the
/// Downloads\otak-kvm folder of the user signed in to this session, written
/// as that user so the user owns the folder and the file (#18).
/// </summary>
internal interface IReceivedFilesLocation
{
    /// <summary>
    /// Runs <paramref name="write"/> with the folder to write into, as the
    /// user. Returns <c>false</c> without running it when no user is signed
    /// in to the session. When the user or the folder cannot be looked up it
    /// throws <see cref="Win32Exception"/>, <see cref="COMException"/> or
    /// <see cref="System.Security.SecurityException"/> and does not run
    /// <paramref name="write"/>; whatever <paramref name="write"/> throws is
    /// passed on.
    /// </summary>
    Task<bool> TryRunAsUserAsync(Func<string, Task> write);

    /// <summary>The location for this process (see <see cref="For"/>).</summary>
    static IReceivedFilesLocation ForThisProcess()
    {
        using var self = WindowsIdentity.GetCurrent();
        return For(self.IsSystem, Process.GetCurrentProcess().SessionId);
    }

    /// <summary>
    /// The installed agent runs as SYSTEM and writes for the user of its
    /// session; any other process (a console run) writes into its own
    /// user's Downloads.
    /// </summary>
    static IReceivedFilesLocation For(bool runsAsSystem, int sessionId) =>
        runsAsSystem
            ? new SessionUserReceivedFilesLocation(sessionId)
            : new CurrentUserReceivedFilesLocation();
}

/// <summary>
/// The process runs as the user (<c>dotnet run</c> in the user's session):
/// write into that user's Downloads folder directly.
/// </summary>
internal sealed class CurrentUserReceivedFilesLocation : IReceivedFilesLocation
{
    public async Task<bool> TryRunAsUserAsync(Func<string, Task> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        await write(KnownFolders.ReceivedFilesIn(token: null)).ConfigureAwait(false);
        return true;
    }
}

/// <summary>
/// The installed agent runs as SYSTEM, whose own profile is not where the
/// user looks. For each file it asks Windows for the token of the user
/// signed in to the agent's session, looks up that user's Downloads folder
/// (redirection included) and writes while impersonating the user, so new
/// folders and files are owned by the user and inherit the folder's ACL.
/// </summary>
internal sealed partial class SessionUserReceivedFilesLocation(int sessionId) : IReceivedFilesLocation
{
    // WTSQueryUserToken: no user is signed in to the session.
    private const int ErrorNoToken = 1008;

    public int SessionId => sessionId;

    public async Task<bool> TryRunAsUserAsync(Func<string, Task> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!WTSQueryUserToken((uint)sessionId, out var raw))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorNoToken)
            {
                return false;
            }

            throw new Win32Exception(error);
        }

        using var token = new SafeAccessTokenHandle(raw);
        await RunAsAsync(token, write).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Runs <paramref name="write"/> with the token user's
    /// Downloads\otak-kvm folder while impersonating that user, across
    /// awaits, and reverts afterwards.
    /// </summary>
    internal static async Task RunAsAsync(SafeAccessTokenHandle token, Func<string, Task> write)
    {
        var directory = KnownFolders.ReceivedFilesIn(token);
        await WindowsIdentity.RunImpersonatedAsync(token, () => write(directory)).ConfigureAwait(false);
    }

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQueryUserToken(uint sessionId, out IntPtr token);
}

/// <summary>The Downloads\otak-kvm folder of a given user, or of the process's own user.</summary>
internal static partial class KnownFolders
{
    private static readonly Guid DownloadsId = new("374DE290-123F-4565-9164-39C4925E467B");

    // KF_FLAG_DONT_VERIFY: return the path even when the folder does not exist yet.
    private const uint DontVerify = 0x00004000;

    /// <summary>
    /// The folder for the user of <paramref name="token"/> (which needs
    /// TOKEN_QUERY and TOKEN_IMPERSONATE and a loaded profile), or for the
    /// process's own user when it is <c>null</c>.
    /// </summary>
    /// <exception cref="COMException">Windows could not give the folder.</exception>
    public static string ReceivedFilesIn(SafeAccessTokenHandle? token)
    {
        var hr = SHGetKnownFolderPath(DownloadsId, DontVerify, token?.DangerousGetHandle() ?? IntPtr.Zero, out var path);
        try
        {
            if (hr < 0 || Marshal.PtrToStringUni(path) is not { Length: > 0 } downloads)
            {
                throw new COMException("SHGetKnownFolderPath(Downloads) failed", hr);
            }

            return Path.Combine(downloads, "otak-kvm");
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
        }
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid folderId, uint flags, IntPtr token, out IntPtr path);
}
