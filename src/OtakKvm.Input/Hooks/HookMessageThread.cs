using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Input.Interop;

namespace OtakKvm.Input.Hooks;

/// <summary>
/// Owns the dedicated message-pump thread required by
/// <c>WH_MOUSE_LL</c> / <c>WH_KEYBOARD_LL</c>. Low-level hooks only fire on
/// the thread that registered them, and that thread must be continuously
/// pumping <c>GetMessage</c> / <c>DispatchMessage</c> or the OS will
/// uninstall the hook after 300ms for unresponsiveness. MWB does the same
/// via <c>InputHook.Start</c> (see <c>Class/InputHook.cs:111-335</c>).
/// <see cref="Switching.CursorCloak"/> runs its window on one as well (#21).
/// The thread runs at <see cref="ThreadPriority.Highest"/>, as MWB's input
/// callback thread does: at Normal, a program that keeps every CPU busy
/// made a mouse callback wait 4 s for a time slice and Windows skipped the
/// hook (#64).
/// </summary>
public sealed class HookMessageThread : IDisposable
{
    /// <summary>How long <see cref="Start"/> waits for the hooks by default.</summary>
    public static readonly TimeSpan DefaultStartTimeout = TimeSpan.FromSeconds(5);

    // Thread message (hwnd = 0) that runs the queued InvokeAsync work.
    private const uint WM_INVOKE = NativeMethods.WM_APP + 1;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new();
    private readonly ConcurrentQueue<(Action Action, TaskCompletionSource Done)> _invokes = new();
    private readonly ILogger _logger;
    private Action<HookMessageThread>? _onThreadAttached;
    private Exception? _startError;
    private int _startCalled;
    private volatile uint _threadId;
    private volatile bool _pumping;
    private volatile bool _disposed;

    public HookMessageThread(ILogger? logger = null, string threadName = "otak-kvm hook pump")
    {
        _logger = logger ?? NullLogger.Instance;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = threadName,
            Priority = ThreadPriority.Highest,
        };
    }

    public uint ThreadId => _threadId;

    /// <summary>
    /// Register <paramref name="onAttached"/> as the work that will run
    /// once the pump thread has started — typically hooking
    /// <c>SetWindowsHookExW</c>. The hooks themselves must be installed
    /// <i>on</i> this thread so their callbacks dispatch here, so all hook
    /// lifecycle lives behind this callback.
    /// </summary>
    /// <remarks>
    /// Returns once <paramref name="onAttached"/> has run and the thread is
    /// pumping. Throws what <paramref name="onAttached"/> threw (the thread
    /// then ends without pumping), or <see cref="TimeoutException"/> when it
    /// has not finished within <paramref name="timeout"/> (default
    /// <see cref="DefaultStartTimeout"/>): a failed install must end the
    /// caller's startup with an error, not hang it (#36).
    /// </remarks>
    public void Start(Action<HookMessageThread> onAttached, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(onAttached);
        if (Interlocked.Exchange(ref _startCalled, 1) != 0)
        {
            throw new InvalidOperationException("HookMessageThread has already been started.");
        }

        var limit = timeout ?? DefaultStartTimeout;
        _onThreadAttached = onAttached;
        _thread.Start();
        if (!_started.Wait(limit))
        {
            throw new TimeoutException(
                $"{_thread.Name} did not finish its start work within {limit.TotalMilliseconds:0} ms.");
        }

        if (_startError is { } error)
        {
            ExceptionDispatchInfo.Throw(error);
        }
    }

    /// <summary>
    /// Run <paramref name="action"/> on the pump thread, where hooks have to
    /// be installed and removed. The task completes when it has run, faults
    /// with its exception, or faults with <see cref="ObjectDisposedException"/>
    /// / <see cref="Win32Exception"/> when the thread is not pumping. It
    /// never completes while the thread is stuck in a callback; callers bound
    /// their wait.
    /// </summary>
    public Task InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_disposed || !_pumping)
        {
            done.SetException(new ObjectDisposedException(nameof(HookMessageThread), "The hook thread is not pumping."));
            return done.Task;
        }

        _invokes.Enqueue((action, done));
        if (!NativeMethods.PostThreadMessageW(_threadId, WM_INVOKE, IntPtr.Zero, IntPtr.Zero))
        {
            // Left in the queue, it is skipped once completed.
            done.TrySetException(new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        return done.Task;
    }

    /// <summary>
    /// Whether the pump thread runs a no-op within <paramref name="timeout"/>
    /// (the agent's liveness answer, #15): <see langword="false"/> while it is
    /// stuck in a callback or once it stopped pumping. Never throws and never
    /// waits longer than <paramref name="timeout"/>.
    /// </summary>
    public async Task<bool> RespondsAsync(TimeSpan timeout)
    {
        try
        {
            await InvokeAsync(static () => { }).WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or ObjectDisposedException or Win32Exception)
        {
            return false;
        }
    }

    private void Run()
    {
        try
        {
            _threadId = NativeMethods.GetCurrentThreadId();

            // Create the message queue now, so PostThreadMessage reaches this
            // thread from the moment Start returns.
            _ = NativeMethods.PeekMessageW(out _, IntPtr.Zero, 0, 0, NativeMethods.PM_NOREMOVE);
            try
            {
                _onThreadAttached?.Invoke(this);
                _pumping = true;
            }
            catch (Exception ex)
            {
                _startError = ex;
                return;
            }
            finally
            {
                _started.Set();
            }

            while (!_disposed)
            {
                var rc = NativeMethods.GetMessageW(out var msg, IntPtr.Zero, 0, 0);
                if (rc == 0 || rc == -1)
                {
                    break;
                }

                if (msg.hwnd == IntPtr.Zero && msg.message == WM_INVOKE)
                {
                    RunInvokes();
                    continue;
                }

                _ = NativeMethods.TranslateMessage(in msg);
                _ = NativeMethods.DispatchMessageW(in msg);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Message pump {ThreadName} terminated unexpectedly", _thread.Name);
        }
        finally
        {
            _pumping = false;
            FailInvokes();
        }
    }

    private void RunInvokes()
    {
        while (_invokes.TryDequeue(out var item))
        {
            if (item.Done.Task.IsCompleted)
            {
                continue;
            }

            try
            {
                item.Action();
                item.Done.TrySetResult();
            }
            catch (Exception ex)
            {
                item.Done.TrySetException(ex);
            }
        }
    }

    private void FailInvokes()
    {
        while (_invokes.TryDequeue(out var item))
        {
            item.Done.TrySetException(new ObjectDisposedException(nameof(HookMessageThread), "The hook thread has ended."));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_threadId != 0)
        {
            _ = NativeMethods.PostThreadMessageW(_threadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }

        if (_thread.IsAlive)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }

        // A thread still inside its start callback (Start timed out) sets
        // _started when it gets out; leave the event to the finalizer then.
        if (!_thread.IsAlive)
        {
            _started.Dispose();
        }
    }
}
