using OtakKvm.Input.Interop;

namespace OtakKvm.Input.Hooks;

/// <summary>
/// What Windows itself knows about input, for <see cref="HookWatchdog"/> to
/// compare with what the hooks saw (#36).
/// </summary>
internal static class InputActivityProbe
{
    /// <summary>
    /// <see cref="Environment.TickCount"/> of the last input in this session
    /// (<c>GetLastInputInfo</c>), or <see langword="null"/> when Windows did
    /// not answer.
    /// </summary>
    public static uint? LastInputTick()
    {
        var info = new NativeMethods.LASTINPUTINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.LASTINPUTINFO>(),
        };
        return NativeMethods.GetLastInputInfo(ref info) ? info.dwTime : null;
    }

    /// <summary>Whether any mouse button is down now (<c>GetAsyncKeyState</c>).</summary>
    public static bool AnyMouseButtonDown()
    {
        ReadOnlySpan<int> buttons =
        [
            NativeMethods.VK_LBUTTON, NativeMethods.VK_RBUTTON, NativeMethods.VK_MBUTTON,
            NativeMethods.VK_XBUTTON1, NativeMethods.VK_XBUTTON2,
        ];
        foreach (var button in buttons)
        {
            // The high bit (so a negative value) is "down now".
            if (NativeMethods.GetAsyncKeyState(button) < 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <see langword="true"/> when the desktop receiving input is the one
    /// <paramref name="threadId"/> (the hook thread) is on, so its hooks
    /// should see that input. <see langword="false"/> while the secure desktop
    /// (UAC prompt, Ctrl+Alt+Del screen, lock screen) or another desktop has
    /// input, and when the input desktop cannot be opened: a process that is
    /// not SYSTEM cannot open the secure desktop.
    /// </summary>
    public static bool IsInputDesktopOf(uint threadId)
    {
        var ours = threadId == 0 ? IntPtr.Zero : NativeMethods.GetThreadDesktop(threadId);
        if (ours == IntPtr.Zero)
        {
            return false;
        }

        var input = NativeMethods.OpenInputDesktop(0, false, NativeMethods.DESKTOP_READOBJECTS);
        if (input == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var inputName = DesktopName(input);
            return inputName is not null
                && string.Equals(inputName, DesktopName(ours), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            _ = NativeMethods.CloseDesktop(input);
        }
    }

    private static unsafe string? DesktopName(IntPtr desktop)
    {
        // Desktop names are short ("Default", "Winlogon"); 256 UTF-16 chars is plenty.
        const int Capacity = 256;
        var buffer = stackalloc char[Capacity];
        if (!NativeMethods.GetUserObjectInformationW(
                desktop, NativeMethods.UOI_NAME, buffer, Capacity * sizeof(char), out _))
        {
            return null;
        }

        return new string(buffer);
    }
}
