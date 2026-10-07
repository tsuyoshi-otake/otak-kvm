using System.ComponentModel;
using System.Runtime.InteropServices;
using OtakKvm.Input.Interop;

namespace OtakKvm.Input.Hooks;

/// <summary>
/// Raw event emitted by <see cref="LowLevelMouseHook"/>. Tagged with the
/// Win32 <c>WM_*</c> message id so callers can dispatch to the right
/// <see cref="OtakKvm.Core.InputEvent"/> subtype.
/// </summary>
public readonly record struct LowLevelMouseEvent(
    int WindowMessage,
    int X,
    int Y,
    int WheelDelta,
    uint XButton,
    uint Flags,
    uint TimestampMs);

/// <summary>
/// Thin wrapper around <c>SetWindowsHookExW(WH_MOUSE_LL, ...)</c>. Must be
/// installed from a thread that is pumping messages (see
/// <see cref="HookMessageThread"/>).
/// </summary>
public sealed class LowLevelMouseHook : IDisposable
{
    private NativeMethods.HookProc? _callback;
    private IntPtr _hook;
    private Action<LowLevelMouseEvent>? _sink;
    private Func<LowLevelMouseEvent, bool>? _absorbingSink;

    /// <summary>
    /// Install a non-absorbing hook. <paramref name="sink"/> is invoked on
    /// the pump thread for every mouse event; the OS always sees the event.
    /// </summary>
    public void Install(Action<LowLevelMouseEvent> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        InstallCore();
        _sink = sink;
    }

    /// <summary>
    /// Install an absorbing hook. <paramref name="sink"/> returns
    /// <see langword="true"/> to swallow the event (hook returns 1 to the
    /// OS — it never reaches the foreground window) or <see langword="false"/>
    /// to pass it on via <c>CallNextHookEx</c>.
    /// </summary>
    public void Install(Func<LowLevelMouseEvent, bool> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        InstallCore();
        _absorbingSink = sink;
    }

    private void InstallCore()
    {
        if (_hook != IntPtr.Zero)
        {
            throw new InvalidOperationException("Hook is already installed.");
        }

        _callback = HookProc;   // keep the delegate alive; GC would otherwise eat it.

        var moduleHandle = NativeMethods.GetModuleHandleW(null);
        _hook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _callback, moduleHandle, 0);
        if (_hook == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "SetWindowsHookExW(WH_MOUSE_LL) failed");
        }
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode != NativeMethods.HC_ACTION)
        {
            return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        var data = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
        var msg = wParam.ToInt32();
        var wheelDelta = (short)((data.MouseData >> 16) & 0xFFFF);
        var xButton = (data.MouseData >> 16) & 0xFFFF;

        var evt = new LowLevelMouseEvent(
            WindowMessage: msg,
            X: data.X,
            Y: data.Y,
            WheelDelta: wheelDelta,
            XButton: xButton,
            Flags: data.Flags,
            TimestampMs: data.Time);

        if (_absorbingSink is { } absorbing)
        {
            if (absorbing(evt))
            {
                return new IntPtr(1);
            }
        }
        else
        {
            _sink?.Invoke(evt);
        }

        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            _ = NativeMethods.UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }

        _sink = null;
        _callback = null;
    }
}
