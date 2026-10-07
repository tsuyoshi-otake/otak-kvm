using System.Collections.Concurrent;

namespace OtakKvm.Core.Diagnostics;

/// <summary>Outcome of <see cref="LogRateLimiter{TKey}.Check"/>.</summary>
/// <param name="Emit">True when the caller should write its log line now.</param>
/// <param name="Suppressed">
/// Occurrences counted since the previous emission for the same key; 0 for the
/// first occurrence. Only meaningful when <paramref name="Emit"/> is true.
/// </param>
public readonly record struct LogGateDecision(bool Emit, long Suppressed);

/// <summary>One key whose suppressed occurrences are being reported by <see cref="LogRateLimiter{TKey}.Drain"/>.</summary>
public readonly record struct SuppressedReport<TKey>(TKey Key, long Suppressed);

/// <summary>
/// Per-key log rate limiter: the first occurrence of a key is reported at
/// once, further occurrences inside <c>window</c> are only counted, and the
/// first occurrence after the window reports again together with the count it
/// swallowed. Occurrences that never get a "next" call (the failure stopped)
/// are reported by <see cref="Drain"/>, so a count is never lost silently.
/// </summary>
/// <remarks>
/// <para>Hot-path cost per call: one dictionary lookup and one uncontended
/// per-key lock; no allocation after a key's first occurrence. Time comes from
/// an injectable <see cref="TimeProvider"/> (monotonic timestamps) so tests
/// control it.</para>
/// <para>Memory is bounded by the number of distinct keys; call
/// <see cref="Forget"/> when a key's owner goes away (peer detached).</para>
/// </remarks>
public sealed class LogRateLimiter<TKey>
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Entry> _entries = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _window;

    public LogRateLimiter(TimeSpan window, TimeProvider? timeProvider = null)
    {
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window), window, "Window must be positive.");
        }

        _window = window;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The reporting window this limiter was built with.</summary>
    public TimeSpan Window => _window;

    /// <summary>
    /// Record one occurrence of <paramref name="key"/> and decide whether it
    /// should be logged now.
    /// </summary>
    public LogGateDecision Check(TKey key)
    {
        var now = _time.GetTimestamp();
        var entry = _entries.GetOrAdd(key, static _ => new Entry());
        lock (entry)
        {
            if (!entry.Reported)
            {
                entry.Reported = true;
                entry.LastReport = now;
                return new LogGateDecision(true, 0);
            }

            if (_time.GetElapsedTime(entry.LastReport, now) >= _window)
            {
                var swallowed = entry.Pending;
                entry.Pending = 0;
                entry.LastReport = now;
                return new LogGateDecision(true, swallowed);
            }

            entry.Pending++;
            return new LogGateDecision(false, 0);
        }
    }

    /// <summary>
    /// Report keys that have swallowed occurrences. With
    /// <paramref name="force"/> false only keys whose window has elapsed are
    /// reported (so a summary is also rate limited); with true every pending
    /// key is reported (streak ended, or shutdown). Each reported key's count
    /// restarts at zero and its window restarts now.
    /// </summary>
    /// <returns>Number of keys reported.</returns>
    public int Drain(Action<SuppressedReport<TKey>> report, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(report);
        var now = _time.GetTimestamp();
        var reported = 0;
        foreach (var (key, entry) in _entries)
        {
            long swallowed;
            lock (entry)
            {
                if (entry.Pending == 0)
                {
                    continue;
                }

                if (!force && _time.GetElapsedTime(entry.LastReport, now) < _window)
                {
                    continue;
                }

                swallowed = entry.Pending;
                entry.Pending = 0;
                entry.LastReport = now;
            }

            report(new SuppressedReport<TKey>(key, swallowed));
            reported++;
        }

        return reported;
    }

    /// <summary>Total occurrences currently counted but not yet reported.</summary>
    public long PendingTotal
    {
        get
        {
            long total = 0;
            foreach (var entry in _entries.Values)
            {
                lock (entry)
                {
                    total += entry.Pending;
                }
            }

            return total;
        }
    }

    /// <summary>
    /// Drop a key's state so its next occurrence is reported as a first one.
    /// </summary>
    /// <returns>
    /// The occurrences that were counted but never reported (0 when the key
    /// is unknown), so the caller can log them before they vanish.
    /// </returns>
    public long Forget(TKey key)
    {
        if (!_entries.TryRemove(key, out var entry))
        {
            return 0;
        }

        lock (entry)
        {
            return entry.Pending;
        }
    }

    private sealed class Entry
    {
        public bool Reported;
        public long LastReport;
        public long Pending;
    }
}
