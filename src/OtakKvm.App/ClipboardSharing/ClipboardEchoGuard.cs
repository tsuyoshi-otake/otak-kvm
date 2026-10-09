namespace OtakKvm.App.ClipboardSharing;

/// <summary>
/// Decides whether a local clipboard change is worth sending to the peers.
/// It remembers the text last known to be the same on both sides — the text
/// this machine last sent, or last applied from a peer — and refuses to send
/// that text again. That stops the echo (applying a peer's text raises a
/// clipboard change here, which must not bounce back) and the repeats some
/// apps cause by setting the clipboard several times for one copy.
/// </summary>
/// <remarks>Not thread-safe; <see cref="ClipboardSync"/> serializes calls.</remarks>
public sealed class ClipboardEchoGuard
{
    private string? _shared;

    /// <summary>True when <paramref name="text"/> differs from the shared text.</summary>
    public bool ShouldPublish(string text) => !string.Equals(text, _shared, StringComparison.Ordinal);

    /// <summary>The peers accepted <paramref name="text"/> from this machine.</summary>
    public void MarkPublished(string text) => _shared = text;

    /// <summary>
    /// <paramref name="text"/> from a peer is about to be put on the local
    /// clipboard. Call before writing, because the change notification can
    /// arrive before the write call returns.
    /// </summary>
    public void MarkApplied(string text) => _shared = text;
}
