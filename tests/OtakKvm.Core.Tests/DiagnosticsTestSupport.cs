using Microsoft.Extensions.Logging;

namespace OtakKvm.Core.Tests;

/// <summary>
/// Clock the test moves by hand. Timestamps tick at <see cref="TimeSpan.TicksPerSecond"/>,
/// so <see cref="TimeProvider.GetElapsedTime(long, long)"/> is exact; the wall
/// clock starts at <see cref="Start"/> and moves with them.
/// </summary>
internal sealed class DiagnosticManualClock : TimeProvider
{
    public static readonly DateTimeOffset Start = new(2026, 10, 11, 22, 39, 0, TimeSpan.Zero);

    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public override DateTimeOffset GetUtcNow() => Start + TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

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
internal sealed class DiagnosticLogCapture<T>(LogLevel minimumLevel = LogLevel.Trace) : ILogger<T>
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
