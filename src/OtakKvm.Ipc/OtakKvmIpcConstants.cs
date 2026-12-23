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
    /// Launcher → agent liveness check without parameters; returns an
    /// <see cref="AgentHealthSnapshot"/>. The installed Service calls it
    /// every 10 s and restarts an agent that misses three in a row (#15).
    /// </summary>
    public const string GetAgentHealthMethod = "getAgentHealth";

    /// <summary>
    /// App → Service method with local clipboard text,
    /// <c>{ "text": string }</c>; returns <c>true</c> when it was sent to the
    /// peers, <c>false</c> when the Service refused it.
    /// </summary>
    public const string PublishClipboardTextMethod = "publishClipboardText";

    /// <summary>
    /// Longest clipboard text shared, in UTF-16 chars, in both directions.
    /// The pipe's line limit follows from it
    /// (<see cref="JsonRpc.BoundedLineReader.DefaultMaxLineChars"/>).
    /// </summary>
    public const int MaxClipboardTextChars = 1_000_000;

    /// <summary>
    /// Service → App notification with a clipboard image from a peer:
    /// <c>{ "png": base64 }</c>, within the limits of
    /// <see cref="OtakKvm.Core.ClipboardPng"/>.
    /// </summary>
    public const string ClipboardImageNotification = "clipboardImage";

    /// <summary>
    /// App → Service method with a local clipboard image,
    /// <c>{ "png": base64 }</c>; returns <c>true</c> when it was sent to the
    /// peers, <c>false</c> when the Service refused it.
    /// </summary>
    public const string PublishClipboardImageMethod = "publishClipboardImage";
}
