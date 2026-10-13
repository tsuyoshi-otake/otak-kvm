using Microsoft.Extensions.Logging;

namespace OtakKvm.Transport.Native.Tests;

/// <summary>One captured log call with its structured properties.</summary>
internal sealed record CapturedLogEntry(
    LogLevel Level,
    EventId EventId,
    string Message,
    IReadOnlyDictionary<string, object?> Properties,
    Exception? Exception)
{
    public T Prop<T>(string name) => (T)Properties[name]!;
}

/// <summary>Logger that keeps what it is given so a test can assert on it.</summary>
internal sealed class DiagnosticLogCapture(LogLevel minimumLevel = LogLevel.Trace) : ILogger
{
    private readonly List<CapturedLogEntry> _entries = [];
    private readonly object _gate = new();

    public IReadOnlyList<CapturedLogEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    public IReadOnlyList<CapturedLogEntry> WithId(int id) => [.. Entries.Where(e => e.EventId.Id == id)];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= minimumLevel;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        var properties = new Dictionary<string, object?>();
        if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            foreach (var pair in pairs)
            {
                properties[pair.Key] = pair.Value;
            }
        }

        var entry = new CapturedLogEntry(logLevel, eventId, formatter(state, exception), properties, exception);
        lock (_gate)
        {
            _entries.Add(entry);
        }
    }
}
