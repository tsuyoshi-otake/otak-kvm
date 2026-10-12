using System.Diagnostics;

namespace OtakKvm.Input.Hooks;

/// <summary>Which low-level hook a <see cref="HookHealth"/> record is about.</summary>
internal enum HookKind
{
    Mouse,
    Keyboard,
}

/// <summary>
/// What the low-level hook callbacks record about themselves: when they last
/// ran, how many times, which ones threw and which ones took too long (#36).
/// </summary>
/// <remarks>
/// <para>The callbacks write here on the hook thread with interlocked
/// operations only. They never log: the file sink writes synchronously, and a
/// callback that runs past <c>LowLevelHooksTimeout</c> makes Windows skip the
/// hook and, after repeated timeouts, remove it without notice.
/// <see cref="HookWatchdog"/> reads and reports from its own thread.</para>
/// <para>Times are <see cref="Environment.TickCount"/> milliseconds, the clock
/// <c>GetLastInputInfo</c> uses.</para>
/// </remarks>
internal sealed class HookHealth
{
    /// <summary>A third of the 300 ms <c>LowLevelHooksTimeout</c> default.</summary>
    public static readonly TimeSpan DefaultSlowCallbackThreshold = TimeSpan.FromMilliseconds(100);

    private readonly long _slowTicks;
    private readonly KindStats _mouse = new();
    private readonly KindStats _keyboard = new();
    private int _lastSeenTick = Environment.TickCount;
    private long _events;

    public HookHealth(TimeSpan? slowCallbackThreshold = null)
    {
        SlowCallbackThreshold = slowCallbackThreshold ?? DefaultSlowCallbackThreshold;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(SlowCallbackThreshold, TimeSpan.Zero);
        _slowTicks = (long)(SlowCallbackThreshold.TotalSeconds * Stopwatch.Frequency);
    }

    public TimeSpan SlowCallbackThreshold { get; }

    /// <summary>Tick of the newest hook callback, or of the last (re)install when newer.</summary>
    public uint LastSeenTick => unchecked((uint)Volatile.Read(ref _lastSeenTick));

    /// <summary>Hook callbacks so far (both hooks).</summary>
    public long Events => Interlocked.Read(ref _events);

    /// <summary>The hooks were just (re)installed: input before now is not theirs to have seen.</summary>
    public void MarkInstalled() => Volatile.Write(ref _lastSeenTick, Environment.TickCount);

    /// <summary>Start of a hook callback; returns the timestamp to pass to <see cref="Exit"/>.</summary>
    public long Enter()
    {
        Volatile.Write(ref _lastSeenTick, Environment.TickCount);
        Interlocked.Increment(ref _events);
        return Stopwatch.GetTimestamp();
    }

    /// <summary>End of a hook callback that started at <paramref name="started"/>.</summary>
    public void Exit(HookKind kind, long started)
    {
        var elapsed = Stopwatch.GetTimestamp() - started;
        if (elapsed < _slowTicks)
        {
            return;
        }

        var stats = Stats(kind);
        Interlocked.Increment(ref stats.Slow);
        var max = Interlocked.Read(ref stats.MaxSlowTicks);
        while (elapsed > max)
        {
            var seen = Interlocked.CompareExchange(ref stats.MaxSlowTicks, elapsed, max);
            if (seen == max)
            {
                break;
            }

            max = seen;
        }
    }

    /// <summary>A hook callback threw; the event was passed on to Windows.</summary>
    public void Fault(HookKind kind, Exception ex)
    {
        var stats = Stats(kind);
        _ = Interlocked.CompareExchange(ref stats.FirstFault, ex, null);
        Interlocked.Increment(ref stats.Faults);
    }

    public bool HasFaults(HookKind kind) => Interlocked.Read(ref Stats(kind).Faults) > 0;

    public bool HasSlow(HookKind kind) => Interlocked.Read(ref Stats(kind).Slow) > 0;

    /// <summary>Faults since the previous call and the first of them; resets both.</summary>
    public (long Count, Exception? First) TakeFaults(HookKind kind)
    {
        var stats = Stats(kind);
        var first = Interlocked.Exchange(ref stats.FirstFault, null);
        return (Interlocked.Exchange(ref stats.Faults, 0), first);
    }

    /// <summary>Slow callbacks since the previous call and the longest of them; resets both.</summary>
    public (long Count, TimeSpan Max) TakeSlow(HookKind kind)
    {
        var stats = Stats(kind);
        var max = Interlocked.Exchange(ref stats.MaxSlowTicks, 0);
        var count = Interlocked.Exchange(ref stats.Slow, 0);
        return (count, TimeSpan.FromSeconds((double)max / Stopwatch.Frequency));
    }

    private KindStats Stats(HookKind kind) => kind == HookKind.Mouse ? _mouse : _keyboard;

    private sealed class KindStats
    {
        public long Faults;
        public Exception? FirstFault;
        public long Slow;
        public long MaxSlowTicks;
    }
}
