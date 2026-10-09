namespace OtakKvm.App.ClipboardSharing;

/// <summary>
/// The App half of clipboard sharing: local clipboard text goes to the
/// Service (which broadcasts it to the peers) and peer text pushed by the
/// Service goes onto the local clipboard, with <see cref="ClipboardEchoGuard"/>
/// keeping applied text from bouncing back. Clipboard and IPC access are
/// injected so the decisions can be tested without a desktop or a Service.
/// </summary>
/// <remarks>
/// Calls are serialized: a peer's text arriving while a local change is
/// being published waits for it, so the guard always sees a consistent order.
/// The text is never logged.
/// </remarks>
public sealed class ClipboardSync : IDisposable
{
    private readonly Func<Task<string?>> _readLocal;
    private readonly Func<string, Task<bool>> _writeLocal;
    private readonly Func<string, Task<bool>> _publish;
    private readonly ClipboardEchoGuard _guard = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="readLocal">
    /// Current local clipboard text; null when it holds no text, is marked
    /// as not to be shared, or cannot be opened.
    /// </param>
    /// <param name="writeLocal">Puts text on the local clipboard; false when it could not.</param>
    /// <param name="publish">
    /// Sends text to the peers through the Service; false when the Service
    /// refused it. May throw when the Service is not reachable.
    /// </param>
    public ClipboardSync(
        Func<Task<string?>> readLocal,
        Func<string, Task<bool>> writeLocal,
        Func<string, Task<bool>> publish)
    {
        _readLocal = readLocal ?? throw new ArgumentNullException(nameof(readLocal));
        _writeLocal = writeLocal ?? throw new ArgumentNullException(nameof(writeLocal));
        _publish = publish ?? throw new ArgumentNullException(nameof(publish));
    }

    /// <summary>
    /// The local clipboard changed. Sends its text unless it is what the
    /// peers already have. Returns true when text was sent.
    /// </summary>
    public async Task<bool> OnLocalClipboardChangedAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(true);
        try
        {
            var text = await _readLocal().ConfigureAwait(true);
            if (text is null || !_guard.ShouldPublish(text))
            {
                return false;
            }

            bool accepted;
            try
            {
                accepted = await _publish(text).ConfigureAwait(true);
            }
            catch
            {
                // Service unreachable: the guard is left unchanged, so the
                // next copy of this text is tried again.
                return false;
            }

            if (accepted)
            {
                _guard.MarkPublished(text);
            }

            return accepted;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// A peer's clipboard text arrived. Puts it on the local clipboard.
    /// Returns true when the clipboard was written.
    /// </summary>
    public async Task<bool> ApplyRemoteAsync(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        await _gate.WaitAsync().ConfigureAwait(true);
        try
        {
            _guard.MarkApplied(text);
            return await _writeLocal(text).ConfigureAwait(true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
