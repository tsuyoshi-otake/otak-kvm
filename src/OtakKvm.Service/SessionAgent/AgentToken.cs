using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using static OtakKvm.Service.SessionAgent.SessionAgentNativeMethods;

namespace OtakKvm.Service.SessionAgent;

/// <summary>
/// The session agent's token (#35). The agent runs as SYSTEM in the user's
/// session and also parses what arrives on 15100, 15101, 15201 and the IPC
/// pipe, so the launcher starts it with a copy of its own token from which
/// <c>CreateRestrictedToken</c> has deleted every privilege outside
/// <see cref="KeptPrivileges"/>. A deleted privilege cannot be enabled again
/// from inside the agent.
/// </summary>
/// <remarks>
/// The user, the groups and the integrity level stay SYSTEM's: the ACLs of
/// <c>%ProgramData%\otak-kvm</c> and of the key store, and input injection
/// into elevated windows (UIPI), depend on them. Hooks, <c>SendInput</c>,
/// the clipboard, <c>LockWorkStation</c> and the input desktop need no
/// privilege.
/// </remarks>
internal static class AgentToken
{
    private const uint SePrivilegeEnabled = 0x00000002;

    // The longest privilege name (SeDelegateSessionUserImpersonatePrivilege) has 41 characters.
    private const int NameCapacity = 128;

    /// <summary>
    /// The privileges the agent keeps: SeChangeNotifyPrivilege (traverse
    /// checking, which every process has), SeTcbPrivilege
    /// (<c>WTSQueryUserToken</c> for the signed-in user's token when a file
    /// arrives) and SeImpersonatePrivilege (writing that file while
    /// impersonating the user).
    /// </summary>
    public static IReadOnlySet<string> KeptPrivileges { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "SeChangeNotifyPrivilege",
        "SeTcbPrivilege",
        "SeImpersonatePrivilege",
    };

    /// <summary>The names in <paramref name="held"/> outside <paramref name="kept"/>, in order.</summary>
    public static IReadOnlyList<string> Unneeded(IEnumerable<string> held, IReadOnlySet<string> kept) =>
        [.. held.Where(name => !kept.Contains(name))];

    /// <summary>
    /// A new token of the same type as <paramref name="existing"/> (which
    /// needs TOKEN_DUPLICATE and TOKEN_QUERY) without its privileges outside
    /// <paramref name="kept"/>; the kept ones keep their enabled state. The
    /// handle has the access of <paramref name="existing"/>, no more, and
    /// belongs to the caller.
    /// </summary>
    /// <exception cref="Win32Exception">Reading the token or creating the copy failed.</exception>
    public static IntPtr CreateRestricted(IntPtr existing, IReadOnlySet<string> kept)
    {
        var delete = ReadEntries(existing)
            .Where(privilege => !kept.Contains(privilege.Name))
            .Select(privilege => privilege.Entry)
            .ToArray();
        if (!CreateRestrictedToken(existing, 0, 0, IntPtr.Zero, (uint)delete.Length, delete, 0, IntPtr.Zero, out var restricted))
        {
            throw Failure("CreateRestrictedToken");
        }

        return restricted;
    }

    /// <summary>The privileges of <paramref name="token"/> (TOKEN_QUERY), in the token's order.</summary>
    /// <exception cref="Win32Exception">The token could not be read.</exception>
    public static IReadOnlyList<TokenPrivilege> ReadPrivileges(IntPtr token) =>
        [.. ReadEntries(token).Select(p => new TokenPrivilege(p.Name, (p.Entry.Attributes & SePrivilegeEnabled) != 0))];

    /// <summary>
    /// Logs, once at agent startup, what this process's token holds, like
    /// <c>whoami /priv</c> (9008). A token that cannot be read is a Warning.
    /// </summary>
    public static void ReportCurrentProcess(ILogger logger)
    {
        IReadOnlyList<TokenPrivilege> held;
        try
        {
            held = ReadCurrentProcessPrivileges();
        }
        catch (Win32Exception ex)
        {
            logger.LogWarning(
                KvmLogEvents.SessionAgentToken,
                "Could not read the session agent token's privileges (Win32 error {Win32Error})", ex.NativeErrorCode);
            return;
        }

        Report(logger, held);
    }

    /// <summary>
    /// Information listing <paramref name="held"/>, or a Warning when it
    /// holds a privilege outside <see cref="KeptPrivileges"/> (the agent was
    /// started without the restricted token).
    /// </summary>
    public static void Report(ILogger logger, IReadOnlyList<TokenPrivilege> held)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(held);
        var listed = held.Select(p => p.Enabled ? p.Name : p.Name + " (disabled)").ToArray();
        var unneeded = Unneeded(held.Select(p => p.Name), KeptPrivileges);
        if (unneeded.Count == 0)
        {
            // The cast keeps the array one argument: alone, a string[] would be the params array itself.
            logger.LogInformation(
                KvmLogEvents.SessionAgentToken,
                "Session agent token privileges: {Privileges}", (object)listed);
            return;
        }

        logger.LogWarning(
            KvmLogEvents.SessionAgentToken,
            "Session agent token holds privileges it does not use: {Unneeded}; all: {Privileges}", unneeded, listed);
    }

    private static IReadOnlyList<TokenPrivilege> ReadCurrentProcessPrivileges()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out var token))
        {
            throw Failure("OpenProcessToken");
        }

        try
        {
            return ReadPrivileges(token);
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private static List<(LUID_AND_ATTRIBUTES Entry, string Name)> ReadEntries(IntPtr token)
    {
        // The first call only asks for the size.
        if (GetTokenInformation(token, TokenPrivileges, IntPtr.Zero, 0, out var needed)
            || Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
        {
            throw Failure("GetTokenInformation(TokenPrivileges)");
        }

        var buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (!GetTokenInformation(token, TokenPrivileges, buffer, needed, out _))
            {
                throw Failure("GetTokenInformation(TokenPrivileges)");
            }

            // TOKEN_PRIVILEGES: a DWORD count, then the LUID_AND_ATTRIBUTES array.
            var count = Marshal.ReadInt32(buffer);
            var stride = Marshal.SizeOf<LUID_AND_ATTRIBUTES>();
            var entries = new List<(LUID_AND_ATTRIBUTES, string)>(count);
            for (var i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<LUID_AND_ATTRIBUTES>(buffer + sizeof(int) + (i * stride));
                entries.Add((entry, LookupName(entry.Luid)));
            }

            return entries;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string LookupName(LUID luid)
    {
        var buffer = Marshal.AllocHGlobal(NameCapacity * sizeof(char));
        try
        {
            var length = NameCapacity;
            if (!LookupPrivilegeName(IntPtr.Zero, ref luid, buffer, ref length))
            {
                throw Failure("LookupPrivilegeName");
            }

            return Marshal.PtrToStringUni(buffer, length);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}

/// <summary>One privilege of a token and whether it is enabled.</summary>
internal readonly record struct TokenPrivilege(string Name, bool Enabled);
