using System.Security.AccessControl;
using System.Security.Principal;

namespace OtakKvm.Service;

/// <summary>
/// Access rules for <c>%ProgramData%\otak-kvm</c>, which holds the MWB
/// codes (profiles), the pinned peer keys (<c>peers.json</c>), the
/// layout and the remembered legacy endpoints. <c>%ProgramData%</c> lets every user create files and read what
/// others create, so without this any local user could read the codes or
/// plant a <c>peers.json</c> the Service would trust.
/// </summary>
/// <remarks>
/// <para>The root gets a protected DACL: SYSTEM and Administrators (and the
/// account running the process, for a console run during development) have
/// full control, nobody else has access. Existing children inherit it.</para>
/// <para><c>logs</c> also lets Users read: the App's log viewer reads the
/// files directly, the tray reads the launcher's status file
/// (<c>launcher-status.json</c>) while the pipe is down, and neither log
/// templates nor that file contain secrets.</para>
/// <para>A user who created a file or folder before the root was hardened
/// still owns it, and an owner can always rewrite its DACL, so such entries
/// (and any link) are moved aside (<c>*.untrusted</c>) instead of being
/// loaded.</para>
/// </remarks>
internal static class ProgramDataAcl
{
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>The suffix an untrusted entry is renamed with.</summary>
    public const string QuarantineSuffix = ".untrusted";

    /// <summary>
    /// Applies the rules to <paramref name="root"/> and moves untrusted
    /// entries aside. Never throws for access problems: a console run by a
    /// user who cannot change the folder keeps the folder as it is.
    /// </summary>
    /// <remarks>
    /// The caller may be SYSTEM, so nothing here follows a link: a root,
    /// log folder or entry that is a junction or symlink is renamed, never
    /// entered. The walk runs before and after the DACL is applied so an
    /// entry created in between is caught too.
    /// </remarks>
    public static SecureResult Secure(string root, string logDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        var quarantined = new List<string>();
        var rootInfo = new DirectoryInfo(root);
        var logInfo = new DirectoryInfo(logDirectory);
        try
        {
            // A link planted where the folder should be is moved aside and a
            // real folder takes its place; nothing is done through it.
            MoveAsideIfLink(rootInfo, rootInfo.FullName, quarantined);
            Directory.CreateDirectory(root);
            MoveAsideIfLink(logInfo, Path.GetRelativePath(root, logDirectory), quarantined);
            Directory.CreateDirectory(logDirectory);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return new SecureResult(ex, quarantined);
        }

        rootInfo.Refresh();
        logInfo.Refresh();
        if (IsLink(rootInfo) || IsLink(logInfo))
        {
            return new SecureResult(new IOException("A link replaced the data folder while it was being secured."), quarantined);
        }

        using var self = WindowsIdentity.GetCurrent();
        var current = self.User!;
        Quarantine(rootInfo, logInfo, current, quarantined);

        Exception? aclError = null;
        try
        {
            TakeOwnershipIfUntrusted(rootInfo, current);
            rootInfo.SetAccessControl(CreateRootSecurity(current));
            logInfo.SetAccessControl(CreateLogSecurity());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PrivilegeNotHeldException or IOException)
        {
            aclError = ex;
        }

        Quarantine(rootInfo, logInfo, current, quarantined);
        return new SecureResult(aclError, quarantined);
    }

    /// <summary>
    /// Renames links and entries owned by an untrusted account (a folder as
    /// a whole) without entering them. <c>logs</c> is skipped: the Service
    /// only writes there and nothing in it is loaded.
    /// </summary>
    private static void Quarantine(DirectoryInfo root, DirectoryInfo logs, SecurityIdentifier current, List<string> quarantined)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = 0 };
        var logPath = Path.TrimEndingDirectorySeparator(logs.FullName);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            foreach (var entry in pending.Pop().EnumerateFileSystemInfos("*", options))
            {
                if (entry.Name.EndsWith(QuarantineSuffix, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.TrimEndingDirectorySeparator(entry.FullName), logPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    if (IsLink(entry) || !IsTrustedOwner(OwnerOf(entry), current))
                    {
                        var target = entry.FullName + "."
                            + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)
                            + QuarantineSuffix;
                        if (entry is DirectoryInfo)
                        {
                            Directory.Move(entry.FullName, target);   // renames a junction itself, not its target
                        }
                        else
                        {
                            File.Move(entry.FullName, target);
                        }

                        quarantined.Add(Path.GetRelativePath(root.FullName, entry.FullName));
                    }
                    else if (entry is DirectoryInfo directory)
                    {
                        pending.Push(directory);
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // Cannot inspect or move it; leave it, the loader decides.
                }
            }
        }
    }

    private static void MoveAsideIfLink(DirectoryInfo folder, string name, List<string> quarantined)
    {
        folder.Refresh();
        if (!folder.Exists || !IsLink(folder))
        {
            return;
        }

        Directory.Move(folder.FullName, folder.FullName + "."
            + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)
            + QuarantineSuffix);
        quarantined.Add(name);
    }

    private static bool IsLink(FileSystemInfo entry) =>
        (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    private static SecurityIdentifier? OwnerOf(FileSystemInfo entry) =>
        (entry switch
        {
            DirectoryInfo d => (FileSystemSecurity)d.GetAccessControl(AccessControlSections.Owner),
            FileInfo f => f.GetAccessControl(AccessControlSections.Owner),
            _ => null,
        })?.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;

    /// <summary>
    /// A user who created the root before the Service did owns it, and an
    /// owner can always rewrite the DACL. SYSTEM may make itself the owner.
    /// </summary>
    private static void TakeOwnershipIfUntrusted(DirectoryInfo root, SecurityIdentifier current)
    {
        if (IsTrustedOwner(OwnerOf(root), current))
        {
            return;
        }

        var owner = new DirectorySecurity();
        owner.SetOwner(current);
        root.SetAccessControl(owner);
    }

    /// <summary>
    /// Whether a file owned by <paramref name="owner"/> may be loaded by a
    /// process running as <paramref name="currentUser"/>: SYSTEM,
    /// Administrators, or the process's own account.
    /// </summary>
    public static bool IsTrustedOwner(SecurityIdentifier? owner, SecurityIdentifier currentUser) =>
        owner is not null && (owner == LocalSystem || owner == Administrators || owner == currentUser);

    /// <summary>The protected root DACL.</summary>
    internal static DirectorySecurity CreateRootSecurity(SecurityIdentifier current)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(
            LocalSystem, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            Administrators, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        if (current != LocalSystem)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                current, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        }

        return security;
    }

    /// <summary>The logs DACL: inherited rules plus read for Users.</summary>
    internal static DirectorySecurity CreateLogSecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
        security.AddAccessRule(new FileSystemAccessRule(
            Users,
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }
}

/// <summary>What <see cref="ProgramDataAcl.Secure"/> did.</summary>
/// <param name="AclError">Why the DACL could not be applied, or null.</param>
/// <param name="Quarantined">Entries (relative to the root) moved aside because they are links or another user owns them.</param>
internal sealed record SecureResult(Exception? AclError, IReadOnlyList<string> Quarantined);
