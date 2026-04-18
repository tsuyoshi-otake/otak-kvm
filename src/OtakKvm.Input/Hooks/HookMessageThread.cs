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
/// </summary>
public sealed class HookMessageThread : IDisposable
{
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new();
    private readonly ILogger _logger;
    private Action<HookMessageThread>? _onThreadAttached;
    private volatile uint _threadId;
    private volatile bool _disposed;

    public HookMessageThread(ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "otak-kvm hook pump",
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
    public void Start(Action<HookMessageThread> onAttached)
    {
        ArgumentNullException.ThrowIfNull(onAttached);
        if (_thread.IsAlive)
        {
            throw new InvalidOperationException("HookMessageThread is already running.");
        }

        _onThreadAttached = onAttached;
        _thread.Start();
        _started.Wait();
    }

    private void Run()
    {
        try
        {
            _threadId = NativeMethods.GetCurrentThreadId();
            _onThreadAttached?.Invoke(this);
            _started.Set();

            while (!_disposed)
            {
                var rc = NativeMethods.GetMessageW(out var msg, IntPtr.Zero, 0, 0);
                if (rc == 0 || rc == -1)
                {
                    break;
                }

                _ = NativeMethods.TranslateMessage(in msg);
                _ = NativeMethods.DispatchMessageW(in msg);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Hook message pump terminated unexpectedly");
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

        _started.Dispose();
    }
}
