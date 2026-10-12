using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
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
/// <para>
/// A rejected <c>SendInput</c> (locked workstation, secure desktop) is not
/// an exception: <see cref="Inject"/> returns <see langword="false"/> and
/// <see cref="InjectionFailureReporter"/> logs one line per failure streak.
/// </para>
/// </remarks>
public sealed class InputInjector
{
    private static readonly int InputSize = Marshal.SizeOf<NativeMethods.INPUT>();

    // One INPUT per call; a per-thread buffer saves an array per event.
    [ThreadStatic]
    private static NativeMethods.INPUT[]? t_buffer;

    private readonly InjectionFailureReporter _failures;

    public InputInjector(ILogger? logger = null, TimeProvider? clock = null)
    {
        _failures = new InjectionFailureReporter(logger, clock);
    }

    /// <summary>Failed <c>SendInput</c> calls since start.</summary>
    public long TotalFailures => _failures.TotalFailures;

    /// <summary>
    /// Optional screen configuration cache. If <see langword="null"/>,
    /// every injection samples <see cref="ScreenConfiguration.Snapshot"/>
    /// — correct but cheap (a few GetSystemMetrics calls).
    /// </summary>
    public ScreenConfiguration? ScreenOverride { get; set; }

    /// <summary>
    /// Translate the <paramref name="evt"/> into one or more
    /// <c>SendInput</c> calls. Events that don't map onto local input
    /// (peer lifecycle, matrix updates, clipboard) are ignored. Returns
    /// <see langword="false"/> when Windows rejected the input; never
    /// throws for that.
    /// </summary>
    public bool Inject(InputEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);

        return evt switch
        {
            MouseMoveEvent m => InjectMouseMove(m),
            MouseButtonEvent b => InjectMouseButton(b),
            MouseWheelEvent w => InjectMouseWheel(w),
            KeyEvent k => InjectKey(k),
            // PeerHello/Heartbeat/Goodbye/Clipboard/Matrix — not for injection.
            _ => true,
        };
    }

    private bool InjectMouseMove(MouseMoveEvent evt) => evt.Absolute
        ? InjectMouseMoveAbsolute(evt.VirtualX, evt.VirtualY)
        : InjectMouseMoveRelative(evt.DeltaX, evt.DeltaY);

    private bool InjectMouseMoveAbsolute(int normX, int normY)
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
        return Send(input, nameof(MouseMoveEvent));
    }

    private bool InjectMouseMoveRelative(int dx, int dy)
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
        return Send(input, nameof(MouseMoveEvent));
    }

    private bool InjectMouseButton(MouseButtonEvent evt)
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
            return true;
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
        return Send(input, nameof(MouseButtonEvent));
    }

    private bool InjectMouseWheel(MouseWheelEvent evt)
    {
        var ok = true;
        if (evt.DeltaV != 0)
        {
            ok &= Send(new NativeMethods.INPUT
            {
                Type = NativeMethods.INPUT_MOUSE,
                Mi = new NativeMethods.MOUSEINPUT
                {
                    DwFlags = NativeMethods.MOUSEEVENTF_WHEEL,
                    MouseData = unchecked((uint)evt.DeltaV),
                },
            }, nameof(MouseWheelEvent));
        }

        if (evt.DeltaH != 0)
        {
            ok &= Send(new NativeMethods.INPUT
            {
                Type = NativeMethods.INPUT_MOUSE,
                Mi = new NativeMethods.MOUSEINPUT
                {
                    DwFlags = NativeMethods.MOUSEEVENTF_HWHEEL,
                    MouseData = unchecked((uint)evt.DeltaH),
                },
            }, nameof(MouseWheelEvent));
        }

        return ok;
    }

    private bool InjectKey(KeyEvent evt)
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
        return Send(input, nameof(KeyEvent));
    }

    private bool Send(in NativeMethods.INPUT input, string eventType)
    {
        var buffer = t_buffer ??= new NativeMethods.INPUT[1];
        buffer[0] = input;
        var sent = NativeMethods.SendInput(1, buffer, InputSize) == 1;
        _failures.Report(sent, eventType, sent ? 0 : Marshal.GetLastPInvokeError());
        return sent;
    }
}
