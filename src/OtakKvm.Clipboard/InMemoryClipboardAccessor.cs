namespace OtakKvm.Clipboard;

/// <summary>
/// Headless <see cref="IClipboardAccessor"/> useful for tests and for the
/// Service process when it runs on a desktop without an STA message pump.
/// All operations are synchronous; <see cref="SetTextAsync"/> raises
/// <see cref="TextChanged"/> once per call.
/// </summary>
public sealed class InMemoryClipboardAccessor : IClipboardAccessor
{
    private readonly Lock _gate = new();
    private string? _text;

    public InMemoryClipboardAccessor(string? initial = null) => _text = initial;

    public ValueTask<string?> GetTextAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_text);
        }
    }

    public ValueTask SetTextAsync(string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        string? newText;
        lock (_gate)
        {
            if (string.Equals(_text, text, StringComparison.Ordinal))
            {
                return ValueTask.CompletedTask;
            }

            _text = text;
            newText = _text;
        }

        TextChanged?.Invoke(newText);
        return ValueTask.CompletedTask;
    }

    public event Action<string?>? TextChanged;

    private byte[]? _imagePng;

    public ValueTask<byte[]?> GetImagePngAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_imagePng);
        }
    }

    public ValueTask SetImagePngAsync(byte[] pngBytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        byte[] snapshot;
        lock (_gate)
        {
            _imagePng = pngBytes;
            snapshot = pngBytes;
        }

        ImageChanged?.Invoke(snapshot);
        return ValueTask.CompletedTask;
    }

    public event Action<byte[]>? ImageChanged;
}
