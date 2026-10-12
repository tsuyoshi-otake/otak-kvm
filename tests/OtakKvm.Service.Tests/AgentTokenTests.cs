using System.ComponentModel;
using Microsoft.Extensions.Logging;
using OtakKvm.Service.SessionAgent;
using static OtakKvm.Service.SessionAgent.SessionAgentNativeMethods;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The session agent's restricted token (#35): the privileges it keeps, the
/// Win32 copy that deletes the rest and the startup report (9008). The tests
/// do not run as SYSTEM, so the copy is made from the test process's own
/// token.
/// </summary>
public sealed class AgentTokenTests
{
    private const string ChangeNotify = "SeChangeNotifyPrivilege";

    // A typical LocalSystem token's privileges (what whoami /priv lists for SYSTEM).
    private static readonly string[] LocalSystemPrivileges =
    [
        "SeAssignPrimaryTokenPrivilege", "SeLockMemoryPrivilege", "SeIncreaseQuotaPrivilege", "SeTcbPrivilege",
        "SeSecurityPrivilege", "SeTakeOwnershipPrivilege", "SeLoadDriverPrivilege", "SeSystemProfilePrivilege",
        "SeSystemtimePrivilege", "SeProfileSingleProcessPrivilege", "SeIncreaseBasePriorityPrivilege",
        "SeCreatePagefilePrivilege", "SeCreatePermanentPrivilege", "SeBackupPrivilege", "SeRestorePrivilege",
        "SeShutdownPrivilege", "SeDebugPrivilege", "SeAuditPrivilege", "SeSystemEnvironmentPrivilege",
        ChangeNotify, "SeUndockPrivilege", "SeManageVolumePrivilege", "SeImpersonatePrivilege",
        "SeCreateGlobalPrivilege", "SeIncreaseWorkingSetPrivilege", "SeTimeZonePrivilege",
        "SeCreateSymbolicLinkPrivilege", "SeDelegateSessionUserImpersonatePrivilege",
    ];

    [Fact]
    public void KeptPrivileges_AreTheThreeTheAgentUses()
    {
        AgentToken.KeptPrivileges.Order(StringComparer.Ordinal)
            .ShouldBe(["SeChangeNotifyPrivilege", "SeImpersonatePrivilege", "SeTcbPrivilege"]);
    }

    [Fact]
    public void Unneeded_OfLocalSystem_IsEverythingButTheKeptOnes()
    {
        var unneeded = AgentToken.Unneeded(LocalSystemPrivileges, AgentToken.KeptPrivileges);

        unneeded.ShouldBe(LocalSystemPrivileges.Where(name =>
            name is not ("SeChangeNotifyPrivilege" or "SeTcbPrivilege" or "SeImpersonatePrivilege")));
        unneeded.ShouldContain("SeDebugPrivilege");
        unneeded.ShouldContain("SeTakeOwnershipPrivilege");
        unneeded.ShouldContain("SeBackupPrivilege");
        unneeded.ShouldContain("SeRestorePrivilege");
        unneeded.ShouldContain("SeLoadDriverPrivilege");
        unneeded.ShouldContain("SeAssignPrimaryTokenPrivilege");
    }

    [Fact]
    public void Unneeded_ComparesNamesExactly()
    {
        AgentToken.Unneeded(["setcbprivilege", "SeTcbPrivilege"], AgentToken.KeptPrivileges)
            .ShouldBe(["setcbprivilege"]);
    }

    [Fact]
    public void ReadPrivileges_OfThisProcess_ListsSeChangeNotifyEnabled()
    {
        using var self = OwnToken();

        var held = AgentToken.ReadPrivileges(self.Handle);

        held.ShouldContain(new TokenPrivilege(ChangeNotify, Enabled: true));
        held.ShouldAllBe(p => p.Name.StartsWith("Se") && p.Name.EndsWith("Privilege"));
        held.Select(p => p.Name).ShouldBeUnique();
    }

    [Fact]
    public void ReadPrivileges_ThrowsWin32Exception_ForAnInvalidHandle()
    {
        Should.Throw<Win32Exception>(() => AgentToken.ReadPrivileges(IntPtr.Zero));
    }

    [Fact]
    public void CreateRestricted_DeletesEveryPrivilegeOutsideTheKeptSet_AndLeavesTheOriginal()
    {
        using var self = OwnToken();
        var held = AgentToken.ReadPrivileges(self.Handle);
        SkipUnlessTheTokenHoldsMoreThanChangeNotify(held);

        using var restricted = new TokenHandle(
            AgentToken.CreateRestricted(self.Handle, new HashSet<string>(StringComparer.Ordinal) { ChangeNotify }));

        AgentToken.ReadPrivileges(restricted.Handle).ShouldBe([new TokenPrivilege(ChangeNotify, Enabled: true)]);
        AgentToken.ReadPrivileges(self.Handle).ShouldBe(held);
    }

    [Fact]
    public void CreateRestricted_KeepsTheKeptPrivileges_WithTheirEnabledState()
    {
        using var self = OwnToken();
        var held = AgentToken.ReadPrivileges(self.Handle);
        SkipUnlessTheTokenHoldsMoreThanChangeNotify(held);

        // Prefer a disabled one, so a copy that enabled or dropped it shows.
        var other = held.Where(p => p.Name != ChangeNotify).OrderBy(p => p.Enabled).First();
        var kept = new HashSet<string>(StringComparer.Ordinal) { ChangeNotify, other.Name };
        using var restricted = new TokenHandle(AgentToken.CreateRestricted(self.Handle, kept));

        AgentToken.ReadPrivileges(restricted.Handle).ShouldBe(held.Where(p => kept.Contains(p.Name)));
    }

    [Fact]
    public void CreateRestricted_WithTheAgentsSet_LeavesOnlyKeptPrivileges()
    {
        using var self = OwnToken();
        var held = AgentToken.ReadPrivileges(self.Handle);

        using var restricted = new TokenHandle(AgentToken.CreateRestricted(self.Handle, AgentToken.KeptPrivileges));

        var left = AgentToken.ReadPrivileges(restricted.Handle);
        left.ShouldBe(held.Where(p => AgentToken.KeptPrivileges.Contains(p.Name)));
        AgentToken.Unneeded(left.Select(p => p.Name), AgentToken.KeptPrivileges).ShouldBeEmpty();
    }

    [Fact]
    public void CreateRestricted_ThrowsWin32Exception_ForAnInvalidHandle()
    {
        Should.Throw<Win32Exception>(() => AgentToken.CreateRestricted(IntPtr.Zero, AgentToken.KeptPrivileges));
    }

    [Fact]
    public void Report_ListsThePrivileges_AtInformation_WhenOnlyKeptOnesAreHeld()
    {
        var log = new DiagnosticLogCapture<AgentTokenTests>();

        AgentToken.Report(log,
        [
            new TokenPrivilege(ChangeNotify, Enabled: true),
            new TokenPrivilege("SeTcbPrivilege", Enabled: true),
            new TokenPrivilege("SeImpersonatePrivilege", Enabled: false),
        ]);

        var entry = log.Entries.ShouldHaveSingleItem();
        entry.EventId.Id.ShouldBe(9008);
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Prop<IEnumerable<string>>("Privileges")
            .ShouldBe(["SeChangeNotifyPrivilege", "SeTcbPrivilege", "SeImpersonatePrivilege (disabled)"]);
        entry.Properties.ContainsKey("Unneeded").ShouldBeFalse();
    }

    [Fact]
    public void Report_Warns_AndNamesTheUnneeded_WhenAnotherPrivilegeIsHeld()
    {
        var log = new DiagnosticLogCapture<AgentTokenTests>();

        AgentToken.Report(log,
        [
            new TokenPrivilege(ChangeNotify, Enabled: true),
            new TokenPrivilege("SeDebugPrivilege", Enabled: true),
            new TokenPrivilege("SeBackupPrivilege", Enabled: false),
        ]);

        var entry = log.Entries.ShouldHaveSingleItem();
        entry.EventId.Id.ShouldBe(9008);
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<IEnumerable<string>>("Unneeded").ShouldBe(["SeDebugPrivilege", "SeBackupPrivilege"]);
        entry.Prop<IEnumerable<string>>("Privileges")
            .ShouldBe(["SeChangeNotifyPrivilege", "SeDebugPrivilege", "SeBackupPrivilege (disabled)"]);
    }

    [Fact]
    public void ReportCurrentProcess_LogsThisProcessesPrivileges()
    {
        var log = new DiagnosticLogCapture<AgentTokenTests>();
        using var self = OwnToken();
        var held = AgentToken.ReadPrivileges(self.Handle);

        AgentToken.ReportCurrentProcess(log);

        var entry = log.Entries.ShouldHaveSingleItem();
        entry.EventId.Id.ShouldBe(9008);
        entry.Prop<IEnumerable<string>>("Privileges").ShouldContain(ChangeNotify);
        entry.Level.ShouldBe(
            held.Any(p => !AgentToken.KeptPrivileges.Contains(p.Name)) ? LogLevel.Warning : LogLevel.Information);
    }

    private static void SkipUnlessTheTokenHoldsMoreThanChangeNotify(IReadOnlyList<TokenPrivilege> held)
    {
        if (held.All(p => p.Name == ChangeNotify))
        {
            Assert.Skip("The test process's token holds no privilege besides SeChangeNotifyPrivilege.");
        }
    }

    private static TokenHandle OwnToken()
    {
        OpenProcessToken(GetCurrentProcess(), TOKEN_DUPLICATE | TOKEN_QUERY, out var token).ShouldBeTrue();
        return new TokenHandle(token);
    }

    private sealed class TokenHandle(IntPtr handle) : IDisposable
    {
        public IntPtr Handle { get; } = handle;

        public void Dispose() => CloseHandle(Handle);
    }
}
