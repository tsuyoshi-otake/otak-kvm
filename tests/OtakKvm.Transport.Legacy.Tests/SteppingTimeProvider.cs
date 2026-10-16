namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// A clock that only moves when a timer is due. With <c>autoFire</c> a
/// new timer moves the clock to its due time and fires at once, so a
/// backoff sleep costs no real time; without it, timers wait for
/// <see cref="FirePending"/>. It starts a day in, so a timestamp left at
/// zero by mistake reads as a day-long outage.
/// </summary>
internal sealed class SteppingTimeProvider(bool autoFire) : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<SteppingTimer> _pending = [];
    private static readonly long Start = TimeSpan.FromDays(1).Ticks;
    private long _ticks = Start;

    public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref _ticks) - Start);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new SteppingTimer(this, callback, state, dueTime);
        if (dueTime == Timeout.InfiniteTimeSpan)
        {
            return timer;
        }

        if (autoFire)
        {
            timer.Fire();
        }
        else
        {
            lock (_gate)
            {
                _pending.Add(timer);
            }
        }

        return timer;
    }

    /// <summary>
    /// Whether a timer for <paramref name="dueTime"/> waits for
    /// <see cref="FirePending"/>. The reconnector logs a sleep before it
    /// starts the sleep's timer, so a test that fires one particular sleep
    /// waits for this rather than for the log line.
    /// </summary>
    public bool HasPending(TimeSpan dueTime)
    {
        lock (_gate)
        {
            return _pending.Exists(timer => timer.DueTime == dueTime);
        }
    }

    public void FirePending()
    {
        SteppingTimer[] due;
        lock (_gate)
        {
            due = [.. _pending];
            _pending.Clear();
        }

        foreach (var timer in due)
        {
            timer.Fire();
        }
    }

    private void Forget(SteppingTimer timer)
    {
        lock (_gate)
        {
            _pending.Remove(timer);
        }
    }

    private sealed class SteppingTimer(SteppingTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        private int _disposed;

        public TimeSpan DueTime => dueTime;

        public void Fire()
        {
            if (Volatile.Read(ref _disposed) == 1)
            {
                return;
            }

            Interlocked.Add(ref owner._ticks, dueTime.Ticks);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    callback(state);
                }
            });
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => false;

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
            owner.Forget(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
