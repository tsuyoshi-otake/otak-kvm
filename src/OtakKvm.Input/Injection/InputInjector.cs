using System.ComponentModel;
using System.Runtime.InteropServices;
using OtakKvm.Core;
using OtakKvm.Input.Interop;
using OtakKvm.Input.State;

namespace OtakKvm.Input.Injection;

/// <summary>
/// Turns <see cref="InputEvent"/>s coming off the network into
/// <c>SendInput</c> calls on the local machine. Mouse events use
/// <c>MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK</c> so the receiver
/// can render the peer's coordinates directly on its own virtual desktop
/// without needing a pre-negotiated resolution.
/// </summary>
/// <remarks>
/// <para>
/// The injector runs on whichever thread calls
/// <see cref="Inject"/>; <c>SendInput</c> is safe to call from any thread
/// on Windows 10+. Keyboard injection uses the scan-code path because it
/// survives layouts that remap the virtual key (e.g. an AZERTY
/// receiver receiving a QWERTY-side 'Q' vkey).
/// </para>
/// </remarks>
public sealed class InputInjector
{
    /// <summary>
    /// Optional screen configuration cache. If <see langword="null"/>,
    /// every injection samples <see cref="ScreenConfiguration.Snapshot"/>
    /// — correct but cheap (a few GetSystemMetrics calls).
    /// </summary>
    public ScreenConfiguration? ScreenOverride { get; set; }

    /// <summary>
    /// Translate the <paramref name="evt"/> into one or more
    /// <c>SendInput</c> calls. Events that don't map onto local input
    /// (peer lifecycle, matrix updates, clipboard) are ignored.
    /// </summary>
    public void Inject(InputEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);

        switch (evt)
        {
            case MouseMoveEvent m:
                InjectMouseMove(m);
                return;
            case MouseButtonEvent b:
                InjectMouseButton(b);
                return;
            case MouseWheelEvent w:
                InjectMouseWheel(w);
                return;
            case KeyEvent k:
                InjectKey(k);
                return;
            default:
                // PeerHello/Heartbeat/Goodbye/Clipboard/Matrix — not for injection.
                return;
        }
    }

    private void InjectMouseMove(MouseMoveEvent evt)
    {
        if (evt.Absolute)
        {
            InjectMouseMoveAbsolute(evt.VirtualX, evt.VirtualY);
        }
        else
        {
            InjectMouseMoveRelative(evt.DeltaX, evt.DeltaY);
        }
    }

    private static void InjectMouseMoveAbsolute(int normX, int normY)
    {
        var input = new NativeMethods.INPUT
        {
            Type = NativeMethods.INPUT_MOUSE,
            Mi = new NativeMethods.MOUSEINPUT
            {
                Dx = Math.Clamp(normX, 0, CoordinateMapper.NormalizedMax),
                Dy = Math.Clamp(normY, 0, CoordinateMapper.NormalizedMax),
                DwFlags = NativeMethods.MOUSEEVENTF_MOVE
                        | NativeMethods.MOUSEEVENTF_ABSOLUTE
                        | NativeMethods.MOUSEEVENTF_VIRTUALDESK,
            },
        };
        Send(input);
    }

    private static void InjectMouseMoveRelative(int dx, int dy)
    {
        var input = new NativeMethods.INPUT
        {
            Type = NativeMethods.INPUT_MOUSE,
            Mi = new NativeMethods.MOUSEINPUT
            {
                Dx = dx,
                Dy = dy,
                DwFlags = NativeMethods.MOUSEEVENTF_MOVE,
            },
        };
        Send(input);
    }

    private void InjectMouseButton(MouseButtonEvent evt)
    {
        var flags = (evt.Button, evt.State) switch
        {
            (MouseButton.Left, ButtonState.Down) => NativeMethods.MOUSEEVENTF_LEFTDOWN,
            (MouseButton.Left, ButtonState.Up) => NativeMethods.MOUSEEVENTF_LEFTUP,
            (MouseButton.Right, ButtonState.Down) => NativeMethods.MOUSEEVENTF_RIGHTDOWN,
            (MouseButton.Right, ButtonState.Up) => NativeMethods.MOUSEEVENTF_RIGHTUP,
            (MouseButton.Middle, ButtonState.Down) => NativeMethods.MOUSEEVENTF_MIDDLEDOWN,
            (MouseButton.Middle, ButtonState.Up) => NativeMethods.MOUSEEVENTF_MIDDLEUP,
            (MouseButton.XButton1 or MouseButton.XButton2, ButtonState.Down) => NativeMethods.MOUSEEVENTF_XDOWN,
            (MouseButton.XButton1 or MouseButton.XButton2, ButtonState.Up) => NativeMethods.MOUSEEVENTF_XUP,
            _ => 0u,
        };

        if (flags == 0)
        {
            return;
        }

        var mouseData = evt.Button switch
        {
            MouseButton.XButton1 => NativeMethods.XBUTTON1,
            MouseButton.XButton2 => NativeMethods.XBUTTON2,
            _ => 0u,
        };

        var input = new NativeMethods.INPUT
        {
            Type = NativeMethods.INPUT_MOUSE,
            Mi = new NativeMethods.MOUSEINPUT
            {
                DwFlags = flags,
                MouseData = mouseData,
            },
        };
        Send(input);
    }

    private void InjectMouseWheel(MouseWheelEvent evt)
    {
        if (evt.DeltaV != 0)
        {
            Send(new NativeMethods.INPUT
            {
                Type = NativeMethods.INPUT_MOUSE,
                Mi = new NativeMethods.MOUSEINPUT
                {
                    DwFlags = NativeMethods.MOUSEEVENTF_WHEEL,
                    MouseData = unchecked((uint)evt.DeltaV),
                },
            });
        }

        if (evt.DeltaH != 0)
        {
            Send(new NativeMethods.INPUT
            {
                Type = NativeMethods.INPUT_MOUSE,
                Mi = new NativeMethods.MOUSEINPUT
                {
                    DwFlags = NativeMethods.MOUSEEVENTF_HWHEEL,
                    MouseData = unchecked((uint)evt.DeltaH),
                },
            });
        }
    }

    private static void InjectKey(KeyEvent evt)
    {
        var scan = evt.ScanCode != 0
            ? evt.ScanCode
            : (ushort)NativeMethods.MapVirtualKeyW(evt.VirtualKey, NativeMethods.MAPVK_VK_TO_VSC_EX);

        var flags = NativeMethods.KEYEVENTF_SCANCODE;
        if (evt.Extended)
        {
            flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
        }

        if (evt.State == KeyState.Up)
        {
            flags |= NativeMethods.KEYEVENTF_KEYUP;
        }

        var input = new NativeMethods.INPUT
        {
            Type = NativeMethods.INPUT_KEYBOARD,
            Ki = new NativeMethods.KEYBDINPUT
            {
                WVk = evt.VirtualKey,
                WScan = scan,
                DwFlags = flags,
            },
        };
        Send(input);
    }

    private static void Send(NativeMethods.INPUT input)
    {
        var arr = new[] { input };
        var sent = NativeMethods.SendInput(1, arr, Marshal.SizeOf<NativeMethods.INPUT>());
        if (sent == 0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                $"SendInput failed (type={input.Type})");
        }
    }
}
