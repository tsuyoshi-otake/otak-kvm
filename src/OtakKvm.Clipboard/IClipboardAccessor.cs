namespace OtakKvm.Clipboard;

/// <summary>
/// Abstraction over the local machine's clipboard. Injected into
/// transport-level clipboard pipelines so unit tests can swap in a headless
/// implementation and the Windows-specific accessor can live isolated in one
/// class. Only text is supported by the first milestone; images and files
/// are added later without changing this interface (new record methods).
/// </summary>
public interface IClipboardAccessor
{
    /// <summary>
    /// Return the current clipboard text, or <see langword="null"/> if the
    /// clipboard is empty / holds a non-text payload.
    /// </summary>
    ValueTask<string?> GetTextAsync(CancellationToken ct = default);

    /// <summary>
    /// Replace the clipboard content with the given text.
    /// </summary>
    ValueTask SetTextAsync(string text, CancellationToken ct = default);

    /// <summary>
    /// Raised after a local clipboard change has been observed. The argument
    /// is the latest text (or null). Implementations may coalesce events.
    /// </summary>
    event Action<string?>? TextChanged;
}
