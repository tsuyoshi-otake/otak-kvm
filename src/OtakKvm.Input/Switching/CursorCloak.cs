using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.Hooks;
using OtakKvm.Input.Interop;

namespace OtakKvm.Input.Switching;

/// <summary>
/// Hides the local cursor while another machine has the input (MWB's
/// "Hide mouse at screen edge", <see cref="MachineSwitcher.HideCursorWhenRemote"/>)
/// with a small, almost fully transparent topmost window under the cursor
/// that shows no cursor (#21).
/// </summary>
/// <remarks>
/// <para>
/// <c>ShowCursor</c> cannot do this. Its display count belongs to the
/// calling thread and only counts while the cursor is over one of that
/// thread's windows. The switcher runs on the hook, bridge and IPC threads,
/// none of which has a window, so the cursor stayed visible, and a hide and
/// a show made on different threads would never pair.
/// </para>
/// <para>
/// The cloak owns one thread and one window instead. Any thread may call
/// <see cref="SetHidden"/>; the window thread applies the requests in the
/// order they were made. Hiding puts the window, centred on the cursor,
/// above the other windows without activating it; Windows then asks it for
/// a cursor (<c>WM_SETCURSOR</c>) and it answers none. Showing hides the
/// window. Windows destroys the window with its thread, so an agent that
/// crashes cannot leave the cursor hidden.
/// </para>
/// <para>
/// The cursor is hidden only while it stays on the window (the parked
/// cursor does not move while another machine has the input) and while no
/// topmost window made later covers it.
/// </para>
/// </remarks>
public sealed class CursorCloak : IDisposable
{
    /// <summary>Width and height of the window, centred on the cursor (pixels).</summary>
    internal const int Size = 64;

    private const string ClassName = "otak-kvm cursor cloak";

    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(1);
    private static readonly object RegisterGate = new();
    private static bool _classRegistered;

    private readonly HookMessageThread _thread;
    private readonly Func<(int X, int Y)?> _cursorPosition;
    private readonly ILogger _logger;

    // Written on the window thread only; Start returning publishes the first value.
    private IntPtr _window;
    private volatile bool _disposed;

    private CursorCloak(ILogger logger, Func<(int X, int Y)?> cursorPosition)
    {
        _logger = logger;
        _cursorPosition = cursorPosition;
        _thread = new HookMessageThread(logger, "otak-kvm cursor cloak");
    }

    /// <summary>The window (tests); zero once disposed.</summary>
    internal IntPtr Window => _window;

    /// <summary>
    /// Start the window thread and create the window. Returns
    /// <see langword="null"/> after logging
    /// <see cref="KvmLogEvents.CursorHideUnavailable"/> when that fails; the
    /// cursor then stays visible. Never throws for that.
    /// </summary>
    public static CursorCloak? TryStart(ILogger? logger = null) =>
        TryStart(logger, cursorPosition: null, createWindow: null, HookMessageThread.DefaultStartTimeout);

    /// <param name="logger">See <see cref="TryStart(ILogger?)"/>.</param>
    /// <param name="cursorPosition">
    /// Where the cursor is, or <see langword="null"/> when that cannot be
    /// read; defaults to <c>GetCursorPos</c>.
    /// </param>
    /// <param name="createWindow">Runs on the window thread instead of creating the window (tests).</param>
    /// <param name="startTimeout">Deadline for creating the window.</param>
    internal static CursorCloak? TryStart(
        ILogger? logger,
        Func<(int X, int Y)?>? cursorPosition,
        Func<IntPtr>? createWindow,
        TimeSpan startTimeout)
    {
        var cloak = new CursorCloak(logger ?? NullLogger.Instance, cursorPosition ?? ReadCursorPosition);
        try
        {
            cloak._thread.Start(_ => cloak._window = (createWindow ?? CreateWindow)(), startTimeout);
            return cloak;
        }
        catch (Exception ex) when (ex is Win32Exception or TimeoutException)
        {
            cloak._logger.LogWarning(
                KvmLogEvents.CursorHideUnavailable,
                ex,
                "The local cursor cannot be hidden; it stays visible while another machine has the input");
            cloak.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Hide (<see langword="true"/>) or show the local cursor. Never blocks
    /// and never throws: the window thread applies the requests in the order
    /// they were made, and a request that fails is logged as
    /// <see cref="KvmLogEvents.CursorHideFailed"/> and leaves the cursor as
    /// it was. Does nothing after <see cref="Dispose"/>.
    /// </summary>
    public void SetHidden(bool hidden) => _ = SetHiddenAsync(hidden);

    /// <summary>
    /// <see cref="SetHidden"/>, completing once the window thread has applied
    /// the request (tests). Never faults.
    /// </summary>
    internal async Task SetHiddenAsync(bool hidden)
    {
        try
        {
            await _thread.InvokeAsync(() => Apply(hidden)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or Win32Exception)
        {
            // After Dispose the thread is gone on purpose.
            if (!_disposed)
            {
                LogFailure(hidden, "WindowThread", 0, ex);
            }
        }
    }

    /// <summary>Run <paramref name="action"/> on the window thread (tests).</summary>
    internal Task RunOnWindowThreadAsync(Action action) => _thread.InvokeAsync(action);

    /// <summary>Destroy the window, which shows the cursor again, and end its thread.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            // Only the thread that made the window may destroy it. The
            // thread's end would destroy it too; doing it first keeps the
            // window's end from depending on how the thread ends.
            _thread.InvokeAsync(DestroyWindow).Wait(DisposeTimeout);
        }
        catch (AggregateException)
        {
            // Not pumping: the thread ends below and its window goes with it.
        }

        _thread.Dispose();
    }

    // On the window thread.
    private void Apply(bool hidden)
    {
        if (_window == IntPtr.Zero)
        {
            return;
        }

        if (!hidden)
        {
            if (!NativeMethods.SetWindowPos(
                    _window,
                    IntPtr.Zero,
                    0,
                    0,
                    0,
                    0,
                    NativeMethods.SWP_HIDEWINDOW | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                    | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE))
            {
                LogFailure(hidden, "SetWindowPos", Marshal.GetLastPInvokeError(), null);
            }

            return;
        }

        if (_cursorPosition() is not { } at)
        {
            LogFailure(hidden, "CursorPosition", Marshal.GetLastPInvokeError(), null);
            return;
        }

        if (!NativeMethods.SetWindowPos(
                _window,
                NativeMethods.HWND_TOPMOST,
                at.X - (Size / 2),
                at.Y - (Size / 2),
                Size,
                Size,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW))
        {
            LogFailure(hidden, "SetWindowPos", Marshal.GetLastPInvokeError(), null);
        }
    }

    // On the window thread.
    private void DestroyWindow()
    {
        if (_window != IntPtr.Zero)
        {
            _ = NativeMethods.DestroyWindow(_window);
            _window = IntPtr.Zero;
        }
    }

    private void LogFailure(bool hidden, string step, int win32Error, Exception? exception) =>
        _logger.LogWarning(
            KvmLogEvents.CursorHideFailed,
            exception,
            "Cursor {Request} request failed at {Step} (Win32 error {Win32Error})",
            hidden ? "Hide" : "Show",
            step,
            win32Error);

    private static (int X, int Y)? ReadCursorPosition() =>
        NativeMethods.GetCursorPos(out var point) ? (point.X, point.Y) : null;

    // On the window thread: a window belongs to the thread that creates it.
    private static IntPtr CreateWindow()
    {
        var instance = NativeMethods.GetModuleHandleW(null);
        RegisterWindowClass(instance);
        var window = NativeMethods.CreateWindowExW(
            NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW
            | NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_NOACTIVATE,
            ClassName,
            null,
            NativeMethods.WS_POPUP,
            0,
            0,
            Size,
            Size,
            IntPtr.Zero,
            IntPtr.Zero,
            instance,
            IntPtr.Zero);
        if (window == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        // Alpha 1, not 0: the parts of a layered window whose alpha is zero
        // let mouse messages through, and the cursor would then come from the
        // window below.
        if (!NativeMethods.SetLayeredWindowAttributes(window, 0, 1, NativeMethods.LWA_ALPHA))
        {
            var error = Marshal.GetLastPInvokeError();
            _ = NativeMethods.DestroyWindow(window);
            throw new Win32Exception(error);
        }

        return window;
    }

    // Once per process; the class outlives every cloak.
    private static unsafe void RegisterWindowClass(IntPtr instance)
    {
        lock (RegisterGate)
        {
            if (_classRegistered)
            {
                return;
            }

            fixed (char* className = ClassName)
            {
                // No class cursor: Windows shows none of its own over the window.
                var windowClass = new NativeMethods.WNDCLASSEXW
                {
                    CbSize = (uint)sizeof(NativeMethods.WNDCLASSEXW),
                    LpfnWndProc = (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&WindowProc,
                    HInstance = instance,
                    LpszClassName = (IntPtr)className,
                };
                if (NativeMethods.RegisterClassExW(in windowClass) == 0)
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }
            }

            _classRegistered = true;
        }
    }

    [UnmanagedCallersOnly]
    private static IntPtr WindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case NativeMethods.WM_SETCURSOR:
                // The cursor is over the cloak: show none.
                _ = NativeMethods.SetCursor(IntPtr.Zero);
                return 1;
            case NativeMethods.WM_MOUSEACTIVATE:
                // A click that does reach it (touch, pen) neither activates it nor moves the focus.
                return NativeMethods.MA_NOACTIVATE;
            default:
                return NativeMethods.DefWindowProcW(window, message, wParam, lParam);
        }
    }
}
