namespace OtakKvm.Transport.Native.Pairing;

/// <summary>
/// The texts of <see cref="Core.PairingResponseEvent.Reason"/> and
/// <see cref="Quic.PairingOutcome.Reason"/>. They cross the wire, and the App
/// recognises them by substring (<c>FriendlyError.DescribeJoinFailure</c>),
/// so change both together.
/// </summary>
public static class PairingReasons
{
    public const string Paired = "paired";
    public const string NotEnabled = "pairing is not enabled on this host";
    public const string NoCertificate = "no client certificate presented";
    public const string NoInvitation = "no pairing invitation is open on this host";
    public const string AttemptsExhausted = "too many pairing attempts; the invitation is closed";
    public const string InvalidShare = "the pairing message was malformed";
    public const string CodeMismatch = "the invitation code did not match, or the connection was intercepted";
    public const string InvitationClosed = "the invitation was closed before pairing finished";
}
