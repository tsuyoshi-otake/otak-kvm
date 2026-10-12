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
/// <remarks>
/// The callback never throws: an exception from the sink is recorded in the
/// <see cref="HookHealth"/> and the key goes on to Windows (#36).
/// </remarks>
public sealed class LowLevelKeyboardHook : IDisposable
{
    private readonly HookHealth? _health;
    private NativeMethods.HookProc? _callback;
    private IntPtr _hook;
    private Func<LowLevelKeyboardEvent, bool>? _sink;

    public LowLevelKeyboardHook()
        : this(null)
    {
    }

    internal LowLevelKeyboardHook(HookHealth? health) => _health = health;

    /// <summary>
    /// Install the hook. The sink returns <see langword="true"/> to
    /// <b>absorb</b> the key event (do not forward it to the next hook or
    /// target window), or <see langword="false"/> to let it through. Used
    /// by <c>HotkeyProcessor</c> to swallow Ctrl+Alt+F1 etc. so the target
    /// app never sees them.
    /// </summary>
    public void Install(Func<LowLevelKeyboardEvent, bool> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (_hook != IntPtr.Zero)
        {
            throw new InvalidOperationException("Hook is already installed.");
        }

        UseSink(sink);
        _callback = HookProc;

        var moduleHandle = NativeMethods.GetModuleHandleW(null);
        _hook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_KEYBOARD_LL, _callback, moduleHandle, 0);
        if (_hook == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "SetWindowsHookExW(WH_KEYBOARD_LL) failed");
        }
    }

    /// <summary>Set the sink without asking Windows for the hook (tests call <see cref="Dispatch"/>).</summary>
    internal void UseSink(Func<LowLevelKeyboardEvent, bool> sink) => _sink = sink;

    /// <summary>
    /// Back-compat overload for sinks that only observe keys. Never
    /// absorbs.
    /// </summary>
    public void Install(Action<LowLevelKeyboardEvent> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        Install(evt => { sink(evt); return false; });
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode == NativeMethods.HC_ACTION && Dispatch(wParam.ToInt32(), lParam))
        {
            // Non-zero return stops delivery to the target window + other
            // hooks. MWB uses the same trick (InputHook.cs:516-624).
            return new IntPtr(1);
        }

        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>
    /// Run the sink for one <c>HC_ACTION</c> event. Returns
    /// <see langword="true"/> to absorb the key. Never throws: a sink
    /// exception is recorded as a fault and the key is passed on.
    /// </summary>
    internal bool Dispatch(int windowMessage, IntPtr lParam)
    {
        if (_sink is not { } sink)
        {
            return false;
        }

        var started = _health?.Enter() ?? 0;
        try
        {
            var data = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
            return sink(new LowLevelKeyboardEvent(
                WindowMessage: windowMessage,
                VirtualKey: (ushort)data.VkCode,
                ScanCode: (ushort)data.ScanCode,
                Flags: data.Flags,
                TimestampMs: data.Time));
        }
        catch (Exception ex)
        {
            _health?.Fault(HookKind.Keyboard, ex);
            return false;
        }
        finally
        {
            _health?.Exit(HookKind.Keyboard, started);
        }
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
