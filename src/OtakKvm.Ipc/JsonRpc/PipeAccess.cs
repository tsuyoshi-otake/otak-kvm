using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace OtakKvm.Ipc.JsonRpc;

/// <summary>
/// Who may use the control pipe. The installed Service runs as LocalSystem
/// while the tray App runs in the user's session, so the two are different
/// accounts and <see cref="PipeOptions.CurrentUserOnly"/> cannot be used on
/// either end.
/// </summary>
/// <remarks>
/// <para>Server: the process's own account and LocalSystem get full control;
/// locally logged-on users (the INTERACTIVE group, which RDP sessions are
/// also in) may read and write but not create pipe instances, so a user
/// process cannot add a rogue instance next to the Service's; network
/// logons are denied outright, so the pipe is never reachable from another
/// machine.</para>
/// <para>Client: after connecting, the pipe's owner must be the current user
/// (a Service started from a console during development) or LocalSystem
/// (the installed Service). A pipe created first by some other account is
/// refused, which is the squatting protection CurrentUserOnly gave.</para>
/// </remarks>
public static class PipeAccess
{
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Interactive = new(WellKnownSidType.InteractiveSid, null);
    private static readonly SecurityIdentifier Network = new(WellKnownSidType.NetworkSid, null);

    /// <summary>The DACL the Service's pipe instances are created with.</summary>
    public static PipeSecurity CreateServerSecurity()
    {
        using var self = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        // Name the owner explicitly: objects a LocalSystem service creates are
        // otherwise owned by BUILTIN\Administrators, which clients refuse.
        security.SetOwner(self.User!);
        security.AddAccessRule(new PipeAccessRule(Network, PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(LocalSystem, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            Interactive, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return security;
    }

    /// <summary>
    /// Whether a pipe owned by <paramref name="owner"/> is the real Service
    /// for a client running as <paramref name="currentUser"/>.
    /// </summary>
    public static bool IsTrustedServerOwner(SecurityIdentifier? owner, SecurityIdentifier currentUser) =>
        owner is not null && (owner == currentUser || owner == LocalSystem);

    /// <summary>Throws when the connected pipe was not created by a trusted owner.</summary>
    internal static void VerifyServerOwner(NamedPipeClientStream pipe)
    {
        using var self = WindowsIdentity.GetCurrent();
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (!IsTrustedServerOwner(owner, self.User!))
        {
            throw new UnauthorizedAccessException(
                "The otak-kvm pipe is not owned by the Service account; refusing to use it.");
        }
    }

    /// <summary>
    /// Whether a client in Windows session <paramref name="clientSessionId"/>
    /// may use a server running in <paramref name="serverSessionId"/>.
    /// </summary>
    /// <remarks>
    /// The DACL lets every INTERACTIVE user open the pipe, which includes
    /// users of other (RDP / fast-user-switching) sessions. The session agent
    /// runs in the console session and a plain console run in the developer's
    /// session, so a client from any other session is not the user at this
    /// keyboard and is refused.
    /// </remarks>
    public static bool IsAllowedClientSession(uint clientSessionId, uint serverSessionId) =>
        clientSessionId == serverSessionId;

    /// <summary>
    /// The default server-side check: the connected client runs in the
    /// server process's own session. Unknown (the query failed) is refused.
    /// </summary>
    public static bool IsClientInServerSession(NamedPipeServerStream pipe, out uint clientSessionId)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out clientSessionId))
        {
            clientSessionId = uint.MaxValue;
            return false;
        }

        return IsAllowedClientSession(clientSessionId, ServerSessionId.Value);
    }

    private static readonly Lazy<uint> ServerSessionId = new(() =>
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return (uint)self.SessionId;
    });

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(
        Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientSessionId);
}
