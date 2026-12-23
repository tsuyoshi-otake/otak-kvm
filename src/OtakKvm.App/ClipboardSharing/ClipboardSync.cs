namespace OtakKvm.App.ClipboardSharing;

/// <summary>
/// The App half of clipboard sharing: local clipboard content goes to the
/// Service (which broadcasts it to the peers) and peer content pushed by the
/// Service goes onto the local clipboard, with <see cref="ClipboardEchoGuard"/>
/// keeping applied content from bouncing back. Clipboard and IPC access are
/// injected so the decisions can be tested without a desktop or a Service.
/// </summary>
/// <remarks>
/// Calls are serialized: a peer's content arriving while a local change is
/// being published waits for it, so the guard always sees a consistent order.
/// The content is never logged.
/// </remarks>
public sealed class ClipboardSync : IDisposable
{
    private readonly Func<Task<ClipboardContent?>> _readLocal;
    private readonly Func<ClipboardContent, Task<bool>> _writeLocal;
    private readonly Func<ClipboardContent, Task<bool>> _publish;
    private readonly ClipboardEchoGuard _guard = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="readLocal">
    /// Current local clipboard content; null when it holds nothing to share,
    /// is marked as not to be shared, or cannot be opened.
    /// </param>
    /// <param name="writeLocal">Puts content on the local clipboard; false when it could not.</param>
    /// <param name="publish">
    /// Sends content to the peers through the Service; false when the Service
    /// refused it. May throw when the Service is not reachable.
    /// </param>
    public ClipboardSync(
        Func<Task<ClipboardContent?>> readLocal,
        Func<ClipboardContent, Task<bool>> writeLocal,
        Func<ClipboardContent, Task<bool>> publish)
    {
        _readLocal = readLocal ?? throw new ArgumentNullException(nameof(readLocal));
        _writeLocal = writeLocal ?? throw new ArgumentNullException(nameof(writeLocal));
        _publish = publish ?? throw new ArgumentNullException(nameof(publish));
    }

    /// <summary>
    /// The local clipboard changed. Sends its content unless it is what the
    /// peers already have. Returns true when content was sent.
    /// </summary>
    public async Task<bool> OnLocalClipboardChangedAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(true);
        try
        {
            var content = await _readLocal().ConfigureAwait(true);
            if (content is null || !_guard.ShouldPublish(content))
            {
                return false;
            }

            bool accepted;
            try
            {
                accepted = await _publish(content).ConfigureAwait(true);
            }
            catch
            {
                // Service unreachable: the guard is left unchanged, so the
                // next copy of this content is tried again.
                return false;
            }

            if (accepted)
            {
                _guard.MarkPublished(content);
            }

            return accepted;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// A peer's clipboard content arrived. Puts it on the local clipboard.
    /// Returns true when the clipboard was written.
    /// </summary>
    public async Task<bool> ApplyRemoteAsync(ClipboardContent content)
    {
        ArgumentNullException.ThrowIfNull(content);

        await _gate.WaitAsync().ConfigureAwait(true);
        try
        {
            _guard.MarkApplied(content);
            return await _writeLocal(content).ConfigureAwait(true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
