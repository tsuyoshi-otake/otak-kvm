using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using OtakKvm.Service;

namespace OtakKvm.Service.Tests;

/// <summary>
/// For which user a received file is written (#18). Asking Windows for
/// the session user's token needs the installed agent (SYSTEM); a test
/// process checks the choice of location, the folder lookup with a token,
/// and the impersonation with its own token.
/// </summary>
public sealed class ReceivedFilesLocationTests
{
    [Fact]
    public void TheSystemAgent_WritesForTheUserOfItsSession() =>
        IReceivedFilesLocation.For(runsAsSystem: true, sessionId: 3)
            .ShouldBeOfType<SessionUserReceivedFilesLocation>()
            .SessionId.ShouldBe(3);

    [Fact]
    public void AnyOtherProcess_WritesForItsOwnUser() =>
        IReceivedFilesLocation.For(runsAsSystem: false, sessionId: 3)
            .ShouldBeOfType<CurrentUserReceivedFilesLocation>();

    [Fact]
    public void ThisProcess_IsJudgedByItsOwnIdentity()
    {
        using var self = WindowsIdentity.GetCurrent();

        IReceivedFilesLocation.ForThisProcess().GetType()
            .ShouldBe(IReceivedFilesLocation.For(self.IsSystem, 0).GetType());
    }

    [Fact]
    public async Task CurrentUser_IsGivenTheOtakKvmFolderInTheirDownloads()
    {
        string? given = null;

        var ran = await new CurrentUserReceivedFilesLocation().TryRunAsUserAsync(directory =>
        {
            given = directory;
            return Task.CompletedTask;
        });

        ran.ShouldBeTrue();
        Path.IsPathFullyQualified(given.ShouldNotBeNull()).ShouldBeTrue();
        Path.GetFileName(given).ShouldBe("otak-kvm");
    }

    [Fact]
    public void TheFolderLookup_UsesTheGivenToken()
    {
        using var self = WindowsIdentity.GetCurrent();
        using var cannotQuery = WindowsIdentity.GetCurrent(TokenAccessLevels.Duplicate);

        KnownFolders.ReceivedFilesIn(self.AccessToken).ShouldBe(KnownFolders.ReceivedFilesIn(token: null));
        // A token Windows may not read is refused, so the token really is
        // what the lookup goes by.
        Should.Throw<COMException>(() => KnownFolders.ReceivedFilesIn(cannotQuery.AccessToken));
    }

    [Fact]
    public async Task AUsersToken_WritesIntoTheirFolder_WhileImpersonatingThem_EvenAfterAnAwait()
    {
        using var self = WindowsIdentity.GetCurrent();
        string? given = null;
        bool beforeAwait = false, afterAwait = false, sameUser = false;

        await SessionUserReceivedFilesLocation.RunAsAsync(self.AccessToken, async directory =>
        {
            given = directory;
            using (var atStart = WindowsIdentity.GetCurrent(ifImpersonating: true))
            {
                beforeAwait = atStart is not null;
            }

            await Task.Yield();
            using var later = WindowsIdentity.GetCurrent(ifImpersonating: true);
            afterAwait = later is not null;
            sameUser = later?.User == self.User;
        });

        given.ShouldBe(KnownFolders.ReceivedFilesIn(token: null));
        beforeAwait.ShouldBeTrue();
        afterAwait.ShouldBeTrue();
        sameUser.ShouldBeTrue();
        WindowsIdentity.GetCurrent(ifImpersonating: true).ShouldBeNull();
    }

    [Fact]
    public async Task SessionUser_WithoutTheSystemPrivilege_Throws_AndWritesNothing()
    {
        using (var self = WindowsIdentity.GetCurrent())
        {
            Assert.SkipWhen(self.IsSystem, "Running as SYSTEM, which may ask for the session user's token.");
        }

        const int ErrorPrivilegeNotHeld = 1314;
        var location = new SessionUserReceivedFilesLocation(Process.GetCurrentProcess().SessionId);
        var ran = false;

        var ex = await Should.ThrowAsync<Win32Exception>(() => location.TryRunAsUserAsync(_ =>
        {
            ran = true;
            return Task.CompletedTask;
        }));

        ex.NativeErrorCode.ShouldBe(ErrorPrivilegeNotHeld);
        ran.ShouldBeFalse();
    }
}
