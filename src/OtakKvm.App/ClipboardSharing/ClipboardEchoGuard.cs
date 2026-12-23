namespace OtakKvm.App.ClipboardSharing;

/// <summary>
/// Decides whether a local clipboard change is worth sending to the peers.
/// It remembers the content last known to be the same on both sides — what
/// this machine last sent, or last applied from a peer — and refuses to send
/// that again. That stops the echo (applying a peer's content raises a
/// clipboard change here, which must not bounce back) and the repeats some
/// apps cause by setting the clipboard several times for one copy.
/// </summary>
/// <remarks>Not thread-safe; <see cref="ClipboardSync"/> serializes calls.</remarks>
public sealed class ClipboardEchoGuard
{
    private object? _shared;

    /// <summary>True when <paramref name="content"/> differs from the shared content.</summary>
    public bool ShouldPublish(ClipboardContent content) => !content.Identity.Equals(_shared);

    /// <summary>The peers accepted <paramref name="content"/> from this machine.</summary>
    public void MarkPublished(ClipboardContent content) => _shared = content.Identity;

    /// <summary>
    /// <paramref name="content"/> from a peer is about to be put on the local
    /// clipboard. Call before writing, because the change notification can
    /// arrive before the write call returns.
    /// </summary>
    public void MarkApplied(ClipboardContent content) => _shared = content.Identity;
}
