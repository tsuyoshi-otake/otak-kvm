using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Input.Hooks;
using OtakKvm.Input.Hotkeys;
using OtakKvm.Input.Injection;
using OtakKvm.Input.Interop;
using OtakKvm.Input.State;
using OtakKvm.Input.Switching;

namespace OtakKvm.Input;

/// <summary>
/// Public façade over the Windows Input HAL. Composes low-level mouse and
/// keyboard hooks (input capture) with <see cref="InputInjector"/> (input
/// replay), and exposes both sides as the transport-agnostic
/// <see cref="InputEvent"/> hierarchy.
/// </summary>
/// <remarks>
/// Hooks run on a private message-pump thread (<see cref="HookMessageThread"/>);
/// capture callbacks are marshalled onto that thread but the
/// <see cref="Captured"/> channel can be read from anywhere. Injection is
/// synchronous and runs on the caller's thread.
/// </remarks>
public sealed class InputEngine : IDisposable
{
    private readonly ILogger _logger;
    private readonly InputInjector _injector = new();
    private readonly Channel<InputEvent> _captured;
    private readonly HotkeyProcessor _hotkeys = new();
    private readonly EdgeDetector _edgeDetector = new();
    private HookMessageThread? _pump;
    private LowLevelMouseHook? _mouseHook;
    private LowLevelKeyboardHook? _keyboardHook;
    private MachineId _selfId = MachineId.None;
    private MachineSwitcher? _switcher;
    private bool _started;
    private bool _disposed;

    public InputEngine(ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _captured = Channel.CreateUnbounded<InputEvent>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = true,   // hook pump is the only writer
        });

        _hotkeys.HotkeyFired += action => HotkeyFired?.Invoke(action);
        _edgeDetector.EdgeHit += hit => _switcher?.OnEdgeHit(hit);
    }

    /// <summary>
    /// Raised on the hook thread when a recognized hotkey combo is
    /// pressed. Callers should marshal to their own sync context before
    /// touching UI.
    /// </summary>
    public event Action<HotkeyAction>? HotkeyFired;

    /// <summary>Modifier / edge / switcher knobs exposed for wiring.</summary>
    public EdgeDetector EdgeDetector => _edgeDetector;

    /// <summary>Live modifier state from the keyboard hook.</summary>
    public OtakKvm.Input.Hotkeys.ModifierState Modifiers => _hotkeys.Modifiers;

    /// <summary>
    /// Wire the switcher. Optional — without one, edge hits are observed
    /// but do nothing. Call <b>before</b> <see cref="Start"/>.
    /// </summary>
    public void AttachSwitcher(MachineSwitcher switcher)
    {
        _switcher = switcher ?? throw new ArgumentNullException(nameof(switcher));
    }

    /// <summary>
    /// Reader that emits one <see cref="InputEvent"/> per captured hook
    /// event. Populated only while <see cref="Start"/> has been called;
    /// completes on <see cref="Dispose"/>.
    /// </summary>
    public ChannelReader<InputEvent> Captured => _captured.Reader;

    /// <summary>
    /// Install WH_MOUSE_LL + WH_KEYBOARD_LL and start the hook pump. Must
    /// be called from a thread that can safely create additional threads;
    /// idempotent against repeat calls.
    /// </summary>
    /// <param name="selfId">
    /// MachineId to stamp on every captured event's <see cref="InputEvent.Origin"/>.
    /// </param>
    public void Start(MachineId selfId)
    {
        if (_started)
        {
            return;
        }

        ObjectDisposedException.ThrowIf(_disposed, this);

        _selfId = selfId;
        _pump = new HookMessageThread(_logger);
        _pump.Start(_ =>
        {
            _mouseHook = new LowLevelMouseHook();
            _mouseHook.Install(OnMouseCaptured);
            _keyboardHook = new LowLevelKeyboardHook();
            _keyboardHook.Install(OnKeyboardCaptured);
        });

        _started = true;
        _logger.LogInformation("Input engine started (self={SelfId})", _selfId);
    }

    /// <summary>
    /// Replay a remote <see cref="InputEvent"/> on the local machine via
    /// <c>SendInput</c>. Safe to call while capture is active; the OS marks
    /// injected events with <c>LLMHF_INJECTED</c> so the hook can filter
    /// them and we don't feed our own injection back into the pipeline.
    /// </summary>
    public void Inject(InputEvent evt) => _injector.Inject(evt);

    private void OnMouseCaptured(LowLevelMouseEvent raw)
    {
        // Don't feed our own injected events back into the capture stream.
        if ((raw.Flags & NativeMethods.LLMHF_INJECTED) != 0)
        {
            return;
        }

        // Feed the edge detector regardless of active owner — edge hits
        // on a REMOTE-owning machine bring the cursor back home.
        if (raw.WindowMessage == NativeMethods.WM_MOUSEMOVE)
        {
            _edgeDetector.Observe(raw.X, raw.Y);
        }

        var ts = NanosNow();
        InputEvent? evt = raw.WindowMessage switch
        {
            NativeMethods.WM_MOUSEMOVE => BuildMouseMove(raw, ts),
            NativeMethods.WM_LBUTTONDOWN => BuildButton(MouseButton.Left, ButtonState.Down, ts),
            NativeMethods.WM_LBUTTONUP => BuildButton(MouseButton.Left, ButtonState.Up, ts),
            NativeMethods.WM_RBUTTONDOWN => BuildButton(MouseButton.Right, ButtonState.Down, ts),
            NativeMethods.WM_RBUTTONUP => BuildButton(MouseButton.Right, ButtonState.Up, ts),
            NativeMethods.WM_MBUTTONDOWN => BuildButton(MouseButton.Middle, ButtonState.Down, ts),
            NativeMethods.WM_MBUTTONUP => BuildButton(MouseButton.Middle, ButtonState.Up, ts),
            NativeMethods.WM_XBUTTONDOWN => BuildButton(MapXButton(raw.XButton), ButtonState.Down, ts),
            NativeMethods.WM_XBUTTONUP => BuildButton(MapXButton(raw.XButton), ButtonState.Up, ts),
            NativeMethods.WM_MOUSEWHEEL => BuildWheel(raw.WheelDelta, 0, ts),
            NativeMethods.WM_MOUSEHWHEEL => BuildWheel(0, raw.WheelDelta, ts),
            _ => null,
        };

        if (evt is null)
        {
            return;
        }

        _ = _captured.Writer.TryWrite(evt);
    }

    private bool OnKeyboardCaptured(LowLevelKeyboardEvent raw)
    {
        if ((raw.Flags & NativeMethods.LLKHF_INJECTED) != 0)
        {
            return false;
        }

        // Hotkey processor runs first so Ctrl+Alt+F1 is absorbed before
        // it reaches the foreground window.
        var absorbed = _hotkeys.HandleKey(raw);

        // Still emit the key for transport even if it was a modifier,
        // but DON'T emit if the combo was absorbed as a hotkey — we
        // don't want the remote seeing Ctrl+Alt+F1 either.
        if (!absorbed)
        {
            var evt = new KeyEvent
            {
                Origin = _selfId,
                Target = MachineId.None,
                TimestampUnixNs = NanosNow(),
                VirtualKey = raw.VirtualKey,
                ScanCode = raw.ScanCode,
                State = raw.IsKeyUp ? KeyState.Up : KeyState.Down,
                Extended = raw.IsExtended,
            };
            _ = _captured.Writer.TryWrite(evt);
        }

        return absorbed;
    }

    private MouseMoveEvent BuildMouseMove(LowLevelMouseEvent raw, long ts)
    {
        var screen = ScreenConfiguration.Snapshot();
        var (nx, ny) = CoordinateMapper.PixelToNormalized(raw.X, raw.Y, screen);
        return new MouseMoveEvent
        {
            Origin = _selfId,
            Target = MachineId.None,
            TimestampUnixNs = ts,
            DeltaX = 0,
            DeltaY = 0,
            Absolute = true,
            VirtualX = nx,
            VirtualY = ny,
        };
    }

    private MouseButtonEvent BuildButton(MouseButton button, ButtonState state, long ts) => new()
    {
        Origin = _selfId,
        Target = MachineId.None,
        TimestampUnixNs = ts,
        Button = button,
        State = state,
    };

    private MouseWheelEvent BuildWheel(int deltaV, int deltaH, long ts) => new()
    {
        Origin = _selfId,
        Target = MachineId.None,
        TimestampUnixNs = ts,
        DeltaV = deltaV,
        DeltaH = deltaH,
    };

    private static MouseButton MapXButton(uint xButton) => xButton switch
    {
        NativeMethods.XBUTTON2 => MouseButton.XButton2,
        _ => MouseButton.XButton1,
    };

    private static long NanosNow() =>
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _mouseHook?.Dispose();
        _keyboardHook?.Dispose();
        _pump?.Dispose();
        _captured.Writer.TryComplete();
    }
}
