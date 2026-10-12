using System.Text;

namespace OtakKvm.Ipc.JsonRpc;

/// <summary>
/// Reads newline-terminated lines like <see cref="TextReader.ReadLineAsync(CancellationToken)"/>,
/// but refuses a line longer than <see cref="MaxLineChars"/> instead of
/// buffering it without bound: one peer sending a line with no newline
/// could otherwise grow the reader until the process runs out of memory.
/// </summary>
internal sealed class BoundedLineReader
{
    /// <summary>1 MiB of characters: far above any control request the App sends.</summary>
    public const int DefaultMaxLineChars = 1024 * 1024;

    private readonly TextReader _reader;
    private readonly char[] _buffer = new char[4096];
    private readonly StringBuilder _line = new();
    private int _start;
    private int _end;

    public BoundedLineReader(TextReader reader, int maxLineChars = DefaultMaxLineChars)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLineChars, 1);
        _reader = reader;
        MaxLineChars = maxLineChars;
    }

    public int MaxLineChars { get; }

    /// <summary>
    /// The next line without its terminator, or <see langword="null"/> at end
    /// of stream. Throws <see cref="LineTooLongException"/> once a line passes
    /// the limit; the reader is unusable afterwards (the rest of that line is
    /// still unread), so the caller closes the connection.
    /// </summary>
    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        _line.Clear();
        while (true)
        {
            if (_start == _end)
            {
                _start = 0;
                _end = await _reader.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                if (_end == 0)
                {
                    // A final line without a newline is still a line.
                    return _line.Length > 0 ? _line.ToString() : null;
                }
            }

            var span = _buffer.AsSpan(_start, _end - _start);
            var newline = span.IndexOf('\n');
            var take = newline >= 0 ? newline : span.Length;
            if (_line.Length + take > MaxLineChars)
            {
                throw new LineTooLongException(MaxLineChars);
            }

            _line.Append(span[..take]);
            if (newline >= 0)
            {
                _start += newline + 1;
                if (_line.Length > 0 && _line[^1] == '\r')
                {
                    _line.Length--;
                }

                return _line.ToString();
            }

            _start = _end;
        }
    }
}

/// <summary>A line passed <see cref="BoundedLineReader.MaxLineChars"/>.</summary>
public sealed class LineTooLongException(int maxLineChars)
    : IOException($"An IPC line exceeded {maxLineChars} characters.")
{
    public int MaxLineChars { get; } = maxLineChars;
}
