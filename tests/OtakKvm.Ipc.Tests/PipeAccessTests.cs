using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.Ipc.Tests;

/// <summary>
/// The control pipe's access rules: the installed Service (LocalSystem) and
/// the tray App (the logged-on user) must reach each other, nobody on the
/// network may, and a client only trusts a pipe the Service account owns.
/// </summary>
public sealed class PipeAccessTests
{
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Interactive = new(WellKnownSidType.InteractiveSid, null);
    private static readonly SecurityIdentifier Network = new(WellKnownSidType.NetworkSid, null);
    private static readonly SecurityIdentifier SomeUser = new("S-1-5-21-1-2-3-1001");
    private static readonly SecurityIdentifier OtherUser = new("S-1-5-21-1-2-3-1002");

    [Fact]
    public void ServerOwner_TrustsCurrentUserAndLocalSystemOnly()
    {
        Assert.True(PipeAccess.IsTrustedServerOwner(SomeUser, SomeUser));
        Assert.True(PipeAccess.IsTrustedServerOwner(LocalSystem, SomeUser));
        Assert.False(PipeAccess.IsTrustedServerOwner(OtherUser, SomeUser));
        Assert.False(PipeAccess.IsTrustedServerOwner(Interactive, SomeUser));
        Assert.False(PipeAccess.IsTrustedServerOwner(null, SomeUser));
    }

    [Fact]
    public void ServerSecurity_NamesTheServerAccountAsOwner()
    {
        // Left implicit, a LocalSystem service's pipe is owned by
        // Administrators and every client refuses it.
        using var self = WindowsIdentity.GetCurrent();

        var owner = PipeAccess.CreateServerSecurity().GetOwner(typeof(SecurityIdentifier));

        Assert.Equal(self.User, owner);
        Assert.True(PipeAccess.IsTrustedServerOwner((SecurityIdentifier?)owner, self.User!));
    }

    [Fact]
    public void ServerSecurity_DeniesNetworkAndLetsInteractiveUsersTalkButNotHostInstances()
    {
        var rules = PipeAccess.CreateServerSecurity()
            .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        var network = Assert.Single(rules, r => r.IdentityReference == Network);
        Assert.Equal(AccessControlType.Deny, network.AccessControlType);
        Assert.Equal(PipeAccessRights.FullControl, network.PipeAccessRights & PipeAccessRights.FullControl);

        var interactive = Assert.Single(rules, r => r.IdentityReference == Interactive);
        Assert.Equal(AccessControlType.Allow, interactive.AccessControlType);
        Assert.Equal(PipeAccessRights.ReadWrite, interactive.PipeAccessRights & PipeAccessRights.ReadWrite);
        Assert.Equal((PipeAccessRights)0, interactive.PipeAccessRights & PipeAccessRights.CreateNewInstance);

        Assert.Contains(rules, r => r.IdentityReference == LocalSystem
            && r.AccessControlType == AccessControlType.Allow
            && r.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
    }

    [Theory]
    [InlineData(1u, 1u, 0u, null, true)]          // same session
    [InlineData(1u, 1u, 77u, 42, true)]           // same session, any process
    [InlineData(0u, 1u, 42u, 42, true)]           // the trusted launcher from session 0
    [InlineData(0u, 1u, 43u, 42, false)]          // another process from session 0
    [InlineData(2u, 1u, 0u, 42, false)]           // another session, process unknown
    [InlineData(0u, 1u, 42u, null, false)]        // nobody is trusted
    [InlineData(0u, 1u, 0u, 0, false)]            // id 0 is "none", not "unknown"
    [InlineData(0u, 1u, 4294967254u, -42, false)] // a negative id never matches
    public void ClientCheck_AcceptsTheServerSessionAndTheTrustedProcessOnly(
        uint clientSession, uint serverSession, uint clientProcess, int? trustedProcess, bool expected)
    {
        Assert.Equal(expected, PipeAccess.IsAllowedClient(clientSession, serverSession, clientProcess, trustedProcess));
    }
}
