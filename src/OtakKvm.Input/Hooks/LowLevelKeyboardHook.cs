using System.ComponentModel;
using System.Runtime.InteropServices;
using OtakKvm.Input.Interop;

namespace OtakKvm.Input.Hooks;

/// <summary>
/// Raw event emitted by <see cref="LowLevelKeyboardHook"/>.
/// </summary>
public readonly record struct LowLevelKeyboardEvent(
    int WindowMessage,
    ushort VirtualKey,
    ushort ScanCode,
    uint Flags,
    uint TimestampMs)
{
    public bool IsKeyUp =>
        (Flags & NativeMethods.LLKHF_UP) != 0
        || WindowMessage == NativeMethods.WM_KEYUP
        || WindowMessage == NativeMethods.WM_SYSKEYUP;

    public bool IsExtended => (Flags & NativeMethods.LLKHF_EXTENDED) != 0;
}

/// <summary>
/// Thin wrapper around <c>SetWindowsHookExW(WH_KEYBOARD_LL, ...)</c>. Must
/// be installed from a thread that is pumping messages (see
/// <see cref="HookMessageThread"/>).
/// </summary>
public sealed class LowLevelKeyboardHook : IDisposable
{
    private NativeMethods.HookProc? _callback;
    private IntPtr _hook;
    private Action<LowLevelKeyboardEvent>? _sink;

    public void Install(Action<LowLevelKeyboardEvent> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (_hook != IntPtr.Zero)
        {
            throw new InvalidOperationException("Hook is already installed.");
        }

        _sink = sink;
        _callback = HookProc;

        var moduleHandle = NativeMethods.GetModuleHandleW(null);
        _hook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_KEYBOARD_LL, _callback, moduleHandle, 0);
        if (_hook == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "SetWindowsHookExW(WH_KEYBOARD_LL) failed");
        }
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode != NativeMethods.HC_ACTION || _sink is null)
        {
            return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        var data = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
        _sink(new LowLevelKeyboardEvent(
            WindowMessage: wParam.ToInt32(),
            VirtualKey: (ushort)data.VkCode,
            ScanCode: (ushort)data.ScanCode,
            Flags: data.Flags,
            TimestampMs: data.Time));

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
