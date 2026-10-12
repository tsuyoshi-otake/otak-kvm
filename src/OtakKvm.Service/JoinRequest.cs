using System.Net;

namespace OtakKvm.Service;

/// <summary>
/// A validated <c>joinPeer</c> request (<see cref="IpcPayloadReader.ReadJoinRequest"/>).
/// </summary>
/// <param name="Remote">The inviter to dial.</param>
/// <param name="Pin">The invitation code to present; never logged or printed.</param>
/// <param name="DisplayName">The name this host pairs under.</param>
public sealed record JoinRequest(IPEndPoint Remote, string Pin, string DisplayName)
{
    /// <summary>Leaves the invitation code out.</summary>
    public override string ToString() => $"JoinRequest {{ Remote = {Remote}, DisplayName = {DisplayName} }}";
}
