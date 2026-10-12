namespace OtakKvm.Ipc;

/// <summary>
/// Shared constants for the Service ⇄ App named-pipe IPC channel.
/// </summary>
public static class OtakKvmIpcConstants
{
    /// <summary>
    /// Pipe name used for the Service ⇄ App JSON-RPC channel. Matches
    /// the documented path <c>\\.\pipe\otak-kvm.service</c>.
    /// </summary>
    public const string PipeName = "otak-kvm.service";

    /// <summary>
    /// Service → App notification with clipboard text from a peer:
    /// <c>{ "text": string }</c>.
    /// </summary>
    public const string ClipboardTextNotification = "clipboardText";

    /// <summary>
    /// Service → App notification without data (<c>{}</c>): a link came up
    /// or went down, the reason it is down changed, or a listener started or
    /// failed. The App reads the details with <c>getState</c> (#14).
    /// </summary>
    public const string LinkChangedNotification = "linkChanged";

    /// <summary>
    /// App → Service method with local clipboard text,
    /// <c>{ "text": string }</c>; returns <c>true</c> when it was sent to the
    /// peers, <c>false</c> when the Service refused it.
    /// </summary>
    public const string PublishClipboardTextMethod = "publishClipboardText";
}
