using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Input.Hooks;

/// <summary>
/// Watches the low-level hooks from outside the hook thread (#36): reports
/// callbacks that threw or ran long, and reinstalls the hooks when Windows
/// saw input that they did not.
/// </summary>
/// <remarks>
/// <para>Windows removes a low-level hook without telling the process when
/// its callback keeps running past <c>LowLevelHooksTimeout</c>. With the
/// hooks gone the KVM looks dead (no edge crossing, no hotkeys) while the
/// service runs on. <c>GetLastInputInfo</c> still advances for that input,
/// so input newer than the hooks' last callback by more than
/// <see cref="SilenceThresholdMs"/> means they are gone.</para>
/// <para>Input the hooks cannot see is not silence: while the secure desktop
/// (UAC prompt, Ctrl+Alt+Del screen, lock screen) or another desktop has
/// input, the check is skipped and that input is set aside.</para>
/// <para>Reinstalls back off (<see cref="BaseBackoff"/> doubling up to
/// <see cref="MaxBackoff"/>) until the hooks see input again. A reinstall
/// runs on the hook thread; if the thread does not run it within the
/// reinstall timeout, it is stuck and no further reinstall is queued until
/// that one has run.</para>
/// <para>While the mouse hook is off because no peer is connected (#81),
/// Windows' last input is mostly mouse input that nobody should have seen, so
/// a gap proves nothing: it is no outage and logs no 3052. A lost keyboard
/// hook cannot be told apart then, so the hooks are quietly reinstalled at most
/// every <see cref="MaxBackoff"/> while the gap lasts.</para>
/// <para><see cref="CheckAsync"/> runs on one thread at a time (the timer
/// loop, or a test).</para>
/// </remarks>
internal sealed class HookWatchdog : IDisposable
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);

    /// <summary>Input this much newer than the hooks' last callback means they missed it.</summary>
    public const int SilenceThresholdMs = 3000;

    /// <summary>Faults and slow callbacks of one hook are reported at most this often.</summary>
    public static readonly TimeSpan ReportInterval = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan BaseBackoff = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DefaultReinstallTimeout = TimeSpan.FromSeconds(2);

    private static readonly HookKind[] Kinds = [HookKind.Mouse, HookKind.Keyboard];

    private readonly HookHealth _health;
    private readonly Func<Task> _reinstall;
    private readonly Func<uint?> _lastSystemInputTick;
    private readonly Func<bool> _inputDesktopIsOurs;
    private readonly Func<bool> _mouseCaptureOn;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _reinstallTimeout;
    private readonly CancellationTokenSource _stop = new();
    private readonly long?[] _lastFaultReport = new long?[2];
    private readonly long?[] _lastSlowReport = new long?[2];
    private uint? _setAsideThrough;     // input tick seen while another desktop had input
    private Task? _pendingReinstall;    // a reinstall the hook thread has not run yet
    private int _reinstalls;            // in the open outage; 0 = none open
    private long _lastReinstallAt;      // TimeProvider timestamp
    private long _eventsAtReinstall;
    private long? _lastQuietReinstallAt; // TimeProvider timestamp, or when the mouse hook went off; null while it is on
    private Task? _loop;
    private bool _disposed;

    public HookWatchdog(
        HookHealth health,
        Func<Task> reinstall,
        Func<uint?> lastSystemInputTick,
        Func<bool> inputDesktopIsOurs,
        ILogger logger,
        TimeProvider? time = null,
        TimeSpan? reinstallTimeout = null,
        Func<bool>? mouseCaptureOn = null)
    {
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _reinstall = reinstall ?? throw new ArgumentNullException(nameof(reinstall));
        _lastSystemInputTick = lastSystemInputTick ?? throw new ArgumentNullException(nameof(lastSystemInputTick));
        _inputDesktopIsOurs = inputDesktopIsOurs ?? throw new ArgumentNullException(nameof(inputDesktopIsOurs));
        _mouseCaptureOn = mouseCaptureOn ?? (static () => true);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? TimeProvider.System;
        _reinstallTimeout = reinstallTimeout ?? DefaultReinstallTimeout;
    }

    /// <summary>Check every <see cref="CheckInterval"/> until disposed.</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_loop is not null)
        {
            throw new InvalidOperationException("The hook watchdog is already running.");
        }

        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(CheckInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await CheckAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Input hook watchdog check failed");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>One check: report, notice recovery, and reinstall silent hooks.</summary>
    internal async Task CheckAsync(CancellationToken ct = default)
    {
        foreach (var kind in Kinds)
        {
            ReportFaults(kind);
            ReportSlow(kind);
        }

        if (_reinstalls > 0 && _health.Events != _eventsAtReinstall)
        {
            _logger.LogInformation(
                KvmLogEvents.InputHookResumed,
                "Input hooks see input again after {Reinstalls} reinstall(s), {SinceReinstallMs} ms after the last",
                _reinstalls,
                (long)_time.GetElapsedTime(_lastReinstallAt).TotalMilliseconds);
            _reinstalls = 0;
        }

        // Read before the ticks: when the mouse hook comes on in between, its
        // install has already moved LastSeenTick past the older input.
        var mouseCaptureOn = _mouseCaptureOn();
        if (mouseCaptureOn)
        {
            _lastQuietReinstallAt = null;
        }
        else
        {
            _lastQuietReinstallAt ??= _time.GetTimestamp();
        }

        if (_lastSystemInputTick() is not { } lastInput)
        {
            return;
        }

        var seen = _health.LastSeenTick;
        if (_setAsideThrough is { } setAside && unchecked((int)(setAside - seen)) > 0)
        {
            seen = setAside;
        }

        var silentMs = unchecked((int)(lastInput - seen));
        if (silentMs <= SilenceThresholdMs)
        {
            return;
        }

        if (!_inputDesktopIsOurs())
        {
            _setAsideThrough = lastInput;
            return;
        }

        if (_lastQuietReinstallAt is { } lastQuiet)
        {
            if (_time.GetElapsedTime(lastQuiet) >= MaxBackoff)
            {
                _lastQuietReinstallAt = _time.GetTimestamp();
                await ReinstallQuietlyAsync(ct).ConfigureAwait(false);
            }

            return;
        }

        if (_reinstalls > 0 && _time.GetElapsedTime(_lastReinstallAt) < Backoff(_reinstalls))
        {
            return;
        }

        var (outcome, error) = await ReinstallAsync(ct).ConfigureAwait(false);
        _reinstalls++;
        _lastReinstallAt = _time.GetTimestamp();
        _eventsAtReinstall = _health.Events;
        _logger.Log(
            _reinstalls == 1 ? LogLevel.Warning : LogLevel.Debug,
            KvmLogEvents.InputHookSilent,
            error,
            "Input hooks missed input for {SilentMs} ms; reinstall: {Outcome} (attempt {Reinstalls})",
            silentMs,
            outcome,
            _reinstalls);
    }

    // With the mouse hook off. Only a failure is worth a line.
    private async Task ReinstallQuietlyAsync(CancellationToken ct)
    {
        var (outcome, error) = await ReinstallAsync(ct).ConfigureAwait(false);
        if (outcome != "Reinstalled")
        {
            _logger.LogWarning(
                error, "Refreshing the keyboard hook while the mouse hook is off: {Outcome}", outcome);
        }
    }

    private async Task<(string Outcome, Exception? Error)> ReinstallAsync(CancellationToken ct)
    {
        if (_pendingReinstall is { IsCompleted: false })
        {
            return ("PumpUnresponsive", null);
        }

        _pendingReinstall = null;
        Task task;
        try
        {
            task = _reinstall();
        }
        catch (Exception ex)
        {
            return ("Failed", ex);
        }

        try
        {
            await task.WaitAsync(_reinstallTimeout, _time, ct).ConfigureAwait(false);
            return ("Reinstalled", null);
        }
        catch (TimeoutException)
        {
            _pendingReinstall = task;
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return ("PumpUnresponsive", null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ("Failed", ex);
        }
    }

    private static TimeSpan Backoff(int reinstalls)
    {
        var shift = Math.Min(reinstalls - 1, 16);
        var backoff = TimeSpan.FromTicks(BaseBackoff.Ticks << shift);
        return backoff < MaxBackoff ? backoff : MaxBackoff;
    }

    private void ReportFaults(HookKind kind)
    {
        if (!_health.HasFaults(kind) || !Due(_lastFaultReport, kind))
        {
            return;
        }

        var (count, first) = _health.TakeFaults(kind);
        // Never the exception or its message: it can carry a key code.
        _logger.LogError(
            KvmLogEvents.InputHookFault,
            "Input hook callback threw {Count} time(s) ({Kind}); the events went on to Windows. First: {ExceptionType} {StackTrace}",
            count,
            kind,
            first?.GetType().FullName,
            first?.StackTrace);
    }

    private void ReportSlow(HookKind kind)
    {
        if (!_health.HasSlow(kind) || !Due(_lastSlowReport, kind))
        {
            return;
        }

        var (count, max) = _health.TakeSlow(kind);
        _logger.LogWarning(
            KvmLogEvents.InputHookSlow,
            "Input hook callback ran {Count} time(s) for {ThresholdMs} ms or longer ({Kind}); longest {MaxMs} ms",
            count,
            (long)_health.SlowCallbackThreshold.TotalMilliseconds,
            kind,
            (long)max.TotalMilliseconds);
    }

    private bool Due(long?[] lastReport, HookKind kind)
    {
        var now = _time.GetTimestamp();
        if (lastReport[(int)kind] is { } last && _time.GetElapsedTime(last, now) < ReportInterval)
        {
            return false;
        }

        lastReport[(int)kind] = now;
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stop.Cancel();
        try
        {
            _ = _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }

        // A loop still inside a check holds the token; leave the source then.
        if (_loop is null || _loop.IsCompleted)
        {
            _stop.Dispose();
        }
    }
}
