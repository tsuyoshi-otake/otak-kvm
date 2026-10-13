using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Input.Injection;

/// <summary>
/// Turns per-call <c>SendInput</c> results into one log line per failure
/// streak. While the workstation is locked or a secure desktop (UAC,
/// Ctrl+Alt+Del) has the input, every injection fails; logging each one
/// would flood the log, so the first failure of a streak is logged
/// (<see cref="KvmLogEvents.InjectionFailing"/>) and the next success
/// reports how many were lost (<see cref="KvmLogEvents.InjectionRecovered"/>).
/// </summary>
/// <remarks>Thread-safe; remote events from several peers may be injected
/// at once. The success path takes no lock while no streak is open.</remarks>
public sealed class InjectionFailureReporter
{
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private long _streakFailures;   // failures since the streak opened; 0 = no streak
    private long _streakStarted;    // TimeProvider timestamp of the first failure
    private long _totalFailures;

    public InjectionFailureReporter(ILogger? logger = null, TimeProvider? clock = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Failed injections since start, across all streaks.</summary>
    public long TotalFailures => Interlocked.Read(ref _totalFailures);

    /// <summary>True while injections have been failing since the last success.</summary>
    internal bool IsFailing => Interlocked.Read(ref _streakFailures) != 0;

    /// <summary>
    /// Record one <c>SendInput</c> outcome. <paramref name="eventType"/> is
    /// the event type name and <paramref name="win32Error"/> the last
    /// error; both are only used when a streak opens.
    /// </summary>
    public void Report(bool succeeded, string eventType, int win32Error)
    {
        if (succeeded)
        {
            if (Interlocked.Read(ref _streakFailures) == 0)
            {
                return;
            }

            long failures;
            TimeSpan failedFor;
            lock (_gate)
            {
                failures = _streakFailures;
                if (failures == 0)
                {
                    return;
                }

                failedFor = _clock.GetElapsedTime(_streakStarted);
                Interlocked.Exchange(ref _streakFailures, 0);
            }

            _logger.LogInformation(
                KvmLogEvents.InjectionRecovered,
                "Input injection recovered after {Failures} failed events in {FailedForMs} ms",
                failures,
                (long)failedFor.TotalMilliseconds);
            return;
        }

        bool opened;
        lock (_gate)
        {
            opened = _streakFailures == 0;
            if (opened)
            {
                _streakStarted = _clock.GetTimestamp();
            }

            Interlocked.Increment(ref _streakFailures);
            Interlocked.Increment(ref _totalFailures);
        }

        if (opened)
        {
            _logger.LogWarning(
                KvmLogEvents.InjectionFailing,
                "Input injection started failing ({Type}, Win32 error {Win32Error}); further failures are counted until it recovers - expected while the workstation is locked or a secure desktop is shown",
                eventType,
                win32Error);
        }
    }
}
