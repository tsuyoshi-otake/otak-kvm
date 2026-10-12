using Microsoft.Extensions.Logging;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>Thread-safe in-memory logger that keeps each entry's structured properties.</summary>
internal sealed class ListLogger : ILogger
{
    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];

    public sealed record Entry(
        EventId Id,
        LogLevel Level,
        string Message,
        IReadOnlyDictionary<string, object?> Props,
        Exception? Exception)
    {
        public T Prop<T>(string name) => (T)Props[name]!;
    }

    public IReadOnlyList<Entry> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries.ToArray();
            }
        }
    }

    public IReadOnlyList<Entry> WithId(int id) => Entries.Where(e => e.Id.Id == id).ToArray();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var props = state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? pairs.GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value)
            : new Dictionary<string, object?>();
        var entry = new Entry(eventId, logLevel, formatter(state, exception), props, exception);
        lock (_gate)
        {
            _entries.Add(entry);
        }
    }
}
