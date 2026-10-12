using OtakKvm.Input.Interop;

namespace OtakKvm.Input.Hooks;

/// <summary>
/// Reports input-desktop switches (lock screen, UAC prompt, the
/// Ctrl+Alt+Del screen) through
/// <c>SetWinEventHook(EVENT_SYSTEM_DESKTOPSWITCH)</c>. Low-level hooks see
/// no input while another desktop has it, so key-ups made there never
/// reach them; the engine resets its key state on each switch (#38).
/// </summary>
/// <remarks>
/// <para>Install on the hook pump thread (<see cref="HookMessageThread"/>):
/// out-of-context WinEvents are delivered through the installing thread's
/// message loop, so the callback runs there, next to the hook callbacks.</para>
/// <para><c>UnhookWinEvent</c> is documented to run on the installing
/// thread; <see cref="Dispose"/> calls it from the disposing thread as a
/// best effort, stops forwarding at once, and keeps the callback alive.
/// Windows removes the hook when the pump thread exits.</para>
/// </remarks>
public sealed class DesktopSwitchWatcher : IDisposable
{
    private NativeMethods.WinEventProc? _callback;
    private IntPtr _hook;
    private volatile Action? _onSwitch;

    /// <summary>
    /// Start watching. Returns <see langword="false"/> when Windows refused
    /// the hook; capture still works then, without the desktop-switch reset.
    /// </summary>
    public bool Install(Action onSwitch)
    {
        ArgumentNullException.ThrowIfNull(onSwitch);
        if (_hook != IntPtr.Zero)
        {
            throw new InvalidOperationException("Desktop switch watcher is already installed.");
        }

        _onSwitch = onSwitch;
        _callback = OnWinEvent;
        _hook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_DESKTOPSWITCH,
            NativeMethods.EVENT_SYSTEM_DESKTOPSWITCH,
            IntPtr.Zero,
            _callback,
            0,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT);
        return _hook != IntPtr.Zero;
    }

    private void OnWinEvent(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint idEventThread, uint dwmsEventTime)
    {
        if (eventType == NativeMethods.EVENT_SYSTEM_DESKTOPSWITCH)
        {
            _onSwitch?.Invoke();
        }
    }

    public void Dispose()
    {
        _onSwitch = null;
        if (_hook != IntPtr.Zero)
        {
            _ = NativeMethods.UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
        }
    }
}
