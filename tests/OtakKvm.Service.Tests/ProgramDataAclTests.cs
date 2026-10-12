using System.Security.AccessControl;
using System.Security.Principal;
using OtakKvm.Service;

namespace OtakKvm.Service.Tests;

/// <summary>
/// <c>%ProgramData%\otak-kvm</c> holds codes and pinned peer keys, and
/// <c>%ProgramData%</c> lets every user read and create files
/// (<see cref="ProgramDataAcl"/>). These run on a temp folder as the test
/// user; the installed SYSTEM case needs an MSI install to check.
/// </summary>
public sealed class ProgramDataAclTests : IDisposable
{
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier Everyone = new(WellKnownSidType.WorldSid, null);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "otak-kvm-acl-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        // A scanner may still hold a just-written file; retry briefly.
        for (var attempt = 0; attempt < 5 && Directory.Exists(_root); attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100 * (attempt + 1));
            }
        }
    }

    [Fact]
    public void IsTrustedOwner_AcceptsSystemAdministratorsAndTheCurrentAccountOnly()
    {
        var current = CurrentUser();

        ProgramDataAcl.IsTrustedOwner(LocalSystem, current).ShouldBeTrue();
        ProgramDataAcl.IsTrustedOwner(Administrators, current).ShouldBeTrue();
        ProgramDataAcl.IsTrustedOwner(current, current).ShouldBeTrue();
        ProgramDataAcl.IsTrustedOwner(Users, current).ShouldBeFalse();
        ProgramDataAcl.IsTrustedOwner(Everyone, current).ShouldBeFalse();
        ProgramDataAcl.IsTrustedOwner(null, current).ShouldBeFalse();
    }

    [Fact]
    public void Classify_KeepsTrustedOwners_TakesOverAdministrators_MovesTheRestAndLinksAside()
    {
        var current = CurrentUser();
        var admin = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        var stranger = new SecurityIdentifier("S-1-5-21-1-2-3-1002");
        var members = new HashSet<SecurityIdentifier> { admin };

        ProgramDataAcl.Classify(false, LocalSystem, current, members).ShouldBe(ProgramDataAcl.EntryAction.Keep);
        ProgramDataAcl.Classify(false, Administrators, current, members).ShouldBe(ProgramDataAcl.EntryAction.Keep);
        ProgramDataAcl.Classify(false, current, current, members).ShouldBe(ProgramDataAcl.EntryAction.Keep);
        ProgramDataAcl.Classify(false, admin, current, members).ShouldBe(ProgramDataAcl.EntryAction.Reclaim);
        ProgramDataAcl.Classify(false, stranger, current, members).ShouldBe(ProgramDataAcl.EntryAction.Quarantine);
        ProgramDataAcl.Classify(false, Users, current, members).ShouldBe(ProgramDataAcl.EntryAction.Quarantine);
        ProgramDataAcl.Classify(false, null, current, members).ShouldBe(ProgramDataAcl.EntryAction.Quarantine);
        ProgramDataAcl.Classify(false, admin, current, new HashSet<SecurityIdentifier>()).ShouldBe(ProgramDataAcl.EntryAction.Quarantine);
        ProgramDataAcl.Classify(true, LocalSystem, current, members).ShouldBe(ProgramDataAcl.EntryAction.Quarantine);
        ProgramDataAcl.Classify(true, admin, current, members).ShouldBe(ProgramDataAcl.EntryAction.Quarantine);
    }

    [Fact]
    public void LocalAdministratorMembers_ListsTheGroup()
    {
        // Every Windows install has at least the built-in Administrator
        // account in the group, even when it is disabled.
        ProgramDataAcl.LocalAdministratorMembers().ShouldNotBeEmpty();
    }

    [Fact]
    public void Reclaim_File_KeepsOnlyInheritedRules_AndStaysReadable()
    {
        var current = CurrentUser();
        ProgramDataAcl.Secure(_root, Path.Combine(_root, "logs")).AclError.ShouldBeNull();
        var file = new FileInfo(Path.Combine(_root, "matrix.json"));
        File.WriteAllText(file.FullName, "{}");
        var planted = file.GetAccessControl();
        planted.AddAccessRule(new FileSystemAccessRule(Everyone, FileSystemRights.Modify, AccessControlType.Allow));
        file.SetAccessControl(planted);

        ProgramDataAcl.Reclaim(file, current);

        var rules = new FileInfo(file.FullName).GetAccessControl();
        rules.GetOwner(typeof(SecurityIdentifier)).ShouldBe(current);
        rules.AreAccessRulesProtected.ShouldBeFalse();
        rules.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)).Count.ShouldBe(0);
        Grantees(rules).ShouldBe(new[] { LocalSystem, Administrators, current }.Distinct(), ignoreOrder: true);
        File.ReadAllText(file.FullName).ShouldBe("{}");
    }

    [Fact]
    public void Reclaim_Folder_KeepsOnlyInheritedRules_AndItsFilesStayReadable()
    {
        var current = CurrentUser();
        ProgramDataAcl.Secure(_root, Path.Combine(_root, "logs")).AclError.ShouldBeNull();
        var folder = new DirectoryInfo(Path.Combine(_root, "profiles"));
        folder.Create();
        File.WriteAllText(Path.Combine(folder.FullName, "home.json"), "{}");
        var planted = folder.GetAccessControl();
        planted.AddAccessRule(new FileSystemAccessRule(
            Everyone, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(planted);

        ProgramDataAcl.Reclaim(folder, current);

        var rules = new DirectoryInfo(folder.FullName).GetAccessControl();
        rules.GetOwner(typeof(SecurityIdentifier)).ShouldBe(current);
        rules.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)).Count.ShouldBe(0);
        Grantees(rules).ShouldNotContain(Everyone);
        Grantees(new FileInfo(Path.Combine(folder.FullName, "home.json")).GetAccessControl()).ShouldNotContain(Everyone);
        File.ReadAllText(Path.Combine(folder.FullName, "home.json")).ShouldBe("{}");
    }

    [Fact]
    public void RootSecurity_IsProtected_AndGrantsNobodyElse()
    {
        var current = CurrentUser();
        var rules = ProgramDataAcl.CreateRootSecurity(current);

        rules.AreAccessRulesProtected.ShouldBeTrue();
        Grantees(rules).ShouldBe(new[] { LocalSystem, Administrators, current }.Distinct(), ignoreOrder: true);
    }

    [Fact]
    public void RootSecurity_ForSystem_HasNoExtraEntry()
    {
        Grantees(ProgramDataAcl.CreateRootSecurity(LocalSystem))
            .ShouldBe([LocalSystem, Administrators], ignoreOrder: true);
    }

    [Fact]
    public void Secure_AppliesTheRules_LogsReadableByUsers_RootNot()
    {
        var logs = Path.Combine(_root, "logs");

        var result = ProgramDataAcl.Secure(_root, logs);

        result.AclError.ShouldBeNull();
        var root = new DirectoryInfo(_root).GetAccessControl();
        root.AreAccessRulesProtected.ShouldBeTrue();
        Grantees(root).ShouldNotContain(Users);
        Grantees(root).ShouldNotContain(Everyone);
        var logRules = new DirectoryInfo(logs).GetAccessControl()
            .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>();
        logRules.ShouldContain(r => r.IdentityReference.Equals(Users)
            && r.AccessControlType == AccessControlType.Allow
            && (r.FileSystemRights & FileSystemRights.ReadAndExecute) == FileSystemRights.ReadAndExecute
            && (r.FileSystemRights & FileSystemRights.WriteData) == 0);
    }

    [Fact]
    public void Secure_KeepsFilesOwnedByTheCurrentAccount()
    {
        Directory.CreateDirectory(Path.Combine(_root, "profiles"));
        var profile = Path.Combine(_root, "profiles", "home.json");
        File.WriteAllText(profile, "{}");

        var result = ProgramDataAcl.Secure(_root, Path.Combine(_root, "logs"));

        result.Quarantined.ShouldBeEmpty();
        File.Exists(profile).ShouldBeTrue();
    }

    [Fact]
    public void Secure_TwiceInARow_IsStable()
    {
        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "matrix.json"), "{}");

        ProgramDataAcl.Secure(_root, logs);
        var second = ProgramDataAcl.Secure(_root, logs);

        second.AclError.ShouldBeNull();
        second.Quarantined.ShouldBeEmpty();
        File.Exists(Path.Combine(_root, "matrix.json")).ShouldBeTrue();
    }

    [Fact]
    public void Secure_MovesAJunctionInside_AsideWithoutTouchingItsTarget()
    {
        var data = Path.Combine(_root, "data");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "victim.txt"), "x");
        CreateJunction(Path.Combine(data, "evil"), outside);

        var result = ProgramDataAcl.Secure(data, Path.Combine(data, "logs"));

        result.Quarantined.ShouldContain("evil");
        Directory.Exists(Path.Combine(data, "evil")).ShouldBeFalse();
        Directory.GetDirectories(data, "evil.*" + ProgramDataAcl.QuarantineSuffix).ShouldHaveSingleItem();
        File.Exists(Path.Combine(outside, "victim.txt")).ShouldBeTrue("the target is never entered or renamed");
        new DirectoryInfo(outside).GetAccessControl().AreAccessRulesProtected.ShouldBeFalse("the target keeps its own DACL");
    }

    [Fact]
    public void Secure_RootThatIsAJunction_IsReplacedByARealFolder()
    {
        var data = Path.Combine(_root, "data");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "peers.json"), "{}");
        CreateJunction(data, outside);

        var result = ProgramDataAcl.Secure(data, Path.Combine(data, "logs"));

        result.AclError.ShouldBeNull();
        result.Quarantined.ShouldContain(new DirectoryInfo(data).FullName);
        (new DirectoryInfo(data).Attributes & FileAttributes.ReparsePoint).ShouldBe((FileAttributes)0);
        new DirectoryInfo(data).GetAccessControl().AreAccessRulesProtected.ShouldBeTrue();
        Directory.Exists(Path.Combine(outside, "logs")).ShouldBeFalse("nothing is created through the link");
        File.Exists(Path.Combine(outside, "peers.json")).ShouldBeTrue();
        new DirectoryInfo(outside).GetAccessControl().AreAccessRulesProtected.ShouldBeFalse();
    }

    /// <summary>A directory junction needs no privilege, unlike a symlink.</summary>
    private static void CreateJunction(string link, string target)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "cmd.exe", ["/d", "/c", "mklink", "/J", link, target])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit(10_000).ShouldBeTrue();
        process.ExitCode.ShouldBe(0);
        (new DirectoryInfo(link).Attributes & FileAttributes.ReparsePoint).ShouldNotBe((FileAttributes)0);
    }

    private static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!;
    }

    private static IEnumerable<SecurityIdentifier> Grantees(FileSystemSecurity security) =>
        security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow)
            .Select(r => (SecurityIdentifier)r.IdentityReference)
            .Distinct();
}
