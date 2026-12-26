using System.ComponentModel;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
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
    private readonly InputInjector _injector;
    private readonly Channel<InputEvent> _captured;
    private readonly HotkeyProcessor _hotkeys = new();
    private readonly IMonitorLayout _monitors;
    private readonly EdgeDetector _edgeDetector;
    private readonly HookHealth _hookHealth = new();
    private readonly Lock _hookGate = new();   // hook (re)install vs. Dispose
    private HookMessageThread? _pump;
    private LowLevelMouseHook? _mouseHook;
    private LowLevelKeyboardHook? _keyboardHook;
    private DesktopSwitchWatcher? _desktopSwitch;
    private HookWatchdog? _watchdog;
    private MachineId _selfId = MachineId.None;
    private MachineSwitcher? _switcher;
    private OtakKvm.Input.State.CursorOwnership? _ownership;
    private Action<MachineId, MachineId>? _ownershipSwitchedHandler;
    private CapturedInputGate? _gate;
    private Func<bool>? _anyPeer;
    private bool _mouseCaptureOn = true;    // written on the hook thread under _hookGate
    private int _mouseCaptureUpdatePending; // 0/1; 1 = an update is queued on the hook thread
    private int _calibrateOnNextMove;   // 0/1 flag; 1 = skip the next move
    private int _parkX;                 // parked-cursor anchor (pixels)
    private int _parkY;
    private readonly RemotePointerAccumulator _remotePointer = new();
    private long _lastRemoteEdgeHitMs = long.MinValue / 2;
    private bool _started;
    private bool _disposed;

    /// <param name="logger">Receives the engine's diagnostics.</param>
    /// <param name="monitors">
    /// Where the monitors are, for edge detection and the parked-cursor
    /// anchor; defaults to <see cref="Win32MonitorLayout"/>. Give the
    /// <see cref="MachineSwitcher"/> the same layout, since it parks the
    /// cursor where this engine anchors.
    /// </param>
    public InputEngine(ILogger? logger = null, IMonitorLayout? monitors = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _monitors = monitors ?? Win32MonitorLayout.Instance;
        _edgeDetector = new EdgeDetector(monitors: _monitors);
        _injector = new InputInjector(_logger);
        _captured = Channel.CreateUnbounded<InputEvent>(new UnboundedChannelOptions
        {
            SingleReader = false,
            // The hook pump writes captured input; an ownership switch on
            // another thread writes the releases of keys the old owner held.
            SingleWriter = false,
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
        _switcher.RemoteEntered += OnRemoteEntered;
    }

    // Ownership just crossed into a remote through an edge: its cursor
    // starts at the entry point (runs after OnOwnershipSwitched's reset).
    private void OnRemoteEntered(MachineId target, (int X, int Y) entry) =>
        _remotePointer.Reset(entry.X, entry.Y);

    /// <summary>
    /// Wire the cursor-ownership state. When ownership is remote, input is
    /// absorbed locally and forwarded via <see cref="Captured"/> addressed
    /// to the owner (<see cref="MachineId.None"/> only in ALL PC mode).
    /// When ownership is local, events pass through to the OS unmodified
    /// and <see cref="Captured"/> stays quiet — local input never reaches
    /// peers. Keys, buttons and wheel go through a
    /// <see cref="CapturedInputGate"/>, so a release follows its press and
    /// a switch releases what the previous owner still holds. Call
    /// <b>before</b> <see cref="Start"/>.
    /// </summary>
    public void AttachOwnership(OtakKvm.Input.State.CursorOwnership ownership)
    {
        _ownership = ownership ?? throw new ArgumentNullException(nameof(ownership));
        _ownershipSwitchedHandler = OnOwnershipSwitched;
        _ownership.Switched += _ownershipSwitchedHandler;
        _gate = new CapturedInputGate(
            ownership,
            _injector.Inject,
            evt => _ = _captured.Writer.TryWrite(evt),
            logger: _logger);
    }

    /// <summary>
    /// Say whether any peer is connected, so the mouse hook is installed only
    /// while it has a use (#81). Windows wakes the hook thread for every mouse
    /// event, and with no peer there is no edge to cross and nobody to forward
    /// to. The answer is read again every second and on every ownership
    /// switch, on any thread. The keyboard hook always stays: hotkeys work
    /// without peers. Without this call, or without
    /// <see cref="AttachOwnership"/>, the mouse hook always stays too. Call
    /// <b>before</b> <see cref="Start"/>.
    /// </summary>
    public void AttachPeerPresence(Func<bool> anyPeer) =>
        _anyPeer = anyPeer ?? throw new ArgumentNullException(nameof(anyPeer));

    /// <summary>
    /// Whether a mouse button pressed through the hook is still held on
    /// <paramref name="machine"/> (this PC or the peer that got the press).
    /// The switcher refuses edge pushes during such a drag (#37). False
    /// before <see cref="AttachOwnership"/>.
    /// </summary>
    public bool IsMouseButtonHeldOn(MachineId machine) => _gate?.HoldsButton(machine) == true;

    private void OnOwnershipSwitched(MachineId from, MachineId to)
    {
        // MachineSwitcher parks the local cursor at the primary monitor's
        // center (ParkPoint). Anchor the "parked" position there so
        // each subsequent absorbed WM_MOUSEMOVE's dx = (Pt - center) is
        // the real per-event physical delta (the LL hook's pt is tied
        // to the frozen cursor while we absorb — see MWB's InputHook).
        // Reset the peer-side accumulator to center too. The first hook
        // event after a switch still carries the pre-switch cursor
        // position (SetCursorPos has a one-event lag), so mark it for
        // suppression via _calibrateOnNextMove.
        var (parkX, parkY) = _monitors.ParkPoint();
        Volatile.Write(ref _parkX, parkX);
        Volatile.Write(ref _parkY, parkY);
        _remotePointer.Reset();
        Volatile.Write(ref _calibrateOnNextMove, 1);

        // ALL PC mode absorbs the mouse with no peer connected too.
        RequestMouseCaptureUpdate();
    }

    /// <summary>
    /// Reader that emits one <see cref="InputEvent"/> per captured hook
    /// event. Populated only while <see cref="Start"/> has been called;
    /// completes on <see cref="Dispose"/>.
    /// </summary>
    public ChannelReader<InputEvent> Captured => _captured.Reader;

    /// <summary>Whether the mouse hook is meant to be installed now (#81).</summary>
    internal bool MouseCaptureOn => Volatile.Read(ref _mouseCaptureOn);

    /// <summary>Whether a mouse button is physically down, as Windows sees it (tests replace it).</summary>
    internal Func<bool> AnyMouseButtonDown { get; init; } = InputActivityProbe.AnyMouseButtonDown;

    /// <summary>What the hook callbacks record about themselves (#36).</summary>
    internal HookHealth HookHealth => _hookHealth;

    /// <summary>
    /// Where the parked local cursor is assumed to rest while a remote owns
    /// the input: absorbed moves are measured from here (#37).
    /// </summary>
    internal (int X, int Y) ParkAnchor => (Volatile.Read(ref _parkX), Volatile.Read(ref _parkY));

    /// <summary>
    /// Install WH_MOUSE_LL + WH_KEYBOARD_LL and start the hook pump. Must
    /// be called from a thread that can safely create additional threads;
    /// idempotent against repeat calls once it has succeeded.
    /// </summary>
    /// <param name="selfId">
    /// MachineId to stamp on every captured event's <see cref="InputEvent.Origin"/>.
    /// </param>
    /// <remarks>
    /// Throws when the hooks cannot be installed or do not finish within
    /// <see cref="HookMessageThread.DefaultStartTimeout"/>, after logging
    /// <see cref="KvmLogEvents.InputHooksStartFailed"/>; nothing is left
    /// running and a later call tries again. Once started, a
    /// <see cref="HookWatchdog"/> reports hook faults and slow callbacks and
    /// reinstalls hooks that Windows removed (#36).
    /// </remarks>
    public void Start(MachineId selfId) => Start(selfId, HookMessageThread.DefaultStartTimeout, installHooks: null);

    /// <param name="selfId">See <see cref="Start(MachineId)"/>.</param>
    /// <param name="startTimeout">Deadline for installing the hooks.</param>
    /// <param name="installHooks">Runs on the hook thread instead of installing the low-level hooks (tests).</param>
    internal void Start(MachineId selfId, TimeSpan startTimeout, Action? installHooks)
    {
        if (_started)
        {
            return;
        }

        ObjectDisposedException.ThrowIf(_disposed, this);

        _selfId = selfId;
        var pump = new HookMessageThread(_logger);
        _pump = pump;
        try
        {
            pump.Start(
                _ =>
                {
                    Volatile.Write(ref _mouseCaptureOn, MouseCaptureWanted());
                    (installHooks ?? InstallInputHooks)();
                    _desktopSwitch = new DesktopSwitchWatcher();
                    if (!_desktopSwitch.Install(() => ResetInputState("DesktopSwitch")))
                    {
                        _logger.LogWarning(
                            "Desktop switch notifications unavailable; key state is reset on session changes only");
                    }
                },
                startTimeout);
        }
        catch (Exception ex)
        {
            _logger.LogCritical(
                KvmLogEvents.InputHooksStartFailed,
                ex,
                "Input hooks failed to start (deadline {TimeoutMs} ms); input capture is off",
                (long)startTimeout.TotalMilliseconds);
            lock (_hookGate)
            {
                DisposeInputHooks();
            }

            _desktopSwitch?.Dispose();
            _desktopSwitch = null;
            pump.Dispose();
            _pump = null;
            throw;
        }

        _hookHealth.MarkInstalled();
        _watchdog = new HookWatchdog(
            _hookHealth,
            ReinstallHooksAsync,
            InputActivityProbe.LastInputTick,
            () => InputActivityProbe.IsInputDesktopOf(pump.ThreadId),
            _logger,
            mouseCaptureOn: () =>
            {
                RequestMouseCaptureUpdate();
                return MouseCaptureOn;
            });
        _watchdog.Start();
        _started = true;
        _logger.LogInformation("Input engine started (self={SelfId})", _selfId);
        if (!MouseCaptureOn)
        {
            LogMouseCapture();
        }

        ScreenGeometryReport.Log(_logger, _monitors);
    }

    private bool MouseCaptureWanted() =>
        _anyPeer is null || _ownership is null || !_ownership.IsLocal || _anyPeer();

    // From any thread: the watchdog's timer and every ownership switch. Never
    // waits for the hook thread, and queues at most one update on it. A request
    // that is lost (the thread is ending) or an update that finds the hook
    // still not wanted is made up for by the next timer tick.
    private void RequestMouseCaptureUpdate()
    {
        if (_pump is not { } pump
            || MouseCaptureWanted() == MouseCaptureOn
            || Interlocked.Exchange(ref _mouseCaptureUpdatePending, 1) == 1)
        {
            return;
        }

        _ = UpdateMouseCaptureAsync(pump);
    }

    // Logs off the hook thread: the file sink writes synchronously.
    private async Task UpdateMouseCaptureAsync(HookMessageThread pump)
    {
        var before = MouseCaptureOn;
        try
        {
            await pump.InvokeAsync(UpdateMouseCapture).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Input capture is stopping.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The mouse hook could not be updated; it is tried again");
        }
        finally
        {
            Volatile.Write(ref _mouseCaptureUpdatePending, 0);
        }

        if (MouseCaptureOn != before)
        {
            LogMouseCapture();
        }
    }

    private void LogMouseCapture() => _logger.LogInformation(
        KvmLogEvents.MouseCaptureChanged, "Mouse capture {State}", MouseCaptureOn ? "On" : "Off");

    // On the hook thread.
    private void UpdateMouseCapture()
    {
        lock (_hookGate)
        {
            var wanted = MouseCaptureWanted();
            if (_disposed || wanted == _mouseCaptureOn)
            {
                return;
            }

            if (!wanted)
            {
                // Off before the hook goes, so the watchdog never takes the
                // input it no longer sees for a lost hook.
                Volatile.Write(ref _mouseCaptureOn, false);
                _mouseHook?.Dispose();
                _mouseHook = null;

                // Their releases will not be seen.
                _gate?.ForgetButtons();
            }
            else
            {
                // A press made while the hook was off is unknown to the gate,
                // so an edge push would cut that drag short (#37). Wait for
                // its end; a remote owner needs the mouse at once.
                if (_ownership is { IsLocal: true } && AnyMouseButtonDown())
                {
                    return;
                }

                try
                {
                    InstallMouseHook();
                }
                catch (Win32Exception ex)
                {
                    // On, but missing: the watchdog finds it silent and
                    // reinstalls with its backoff (3052).
                    _logger.LogWarning(ex, "The mouse hook could not be installed again");
                }

                _hookHealth.MarkInstalled();
                Volatile.Write(ref _mouseCaptureOn, true);
            }
        }
    }

    // Caller holds _hookGate, on the hook thread.
    private void InstallMouseHook()
    {
        _mouseHook = new LowLevelMouseHook(_hookHealth);
        _mouseHook.Install(OnMouseCapturedAbsorbing);
    }

    // On the hook thread.
    private void InstallInputHooks()
    {
        lock (_hookGate)
        {
            if (_mouseCaptureOn)
            {
                InstallMouseHook();
            }

            _keyboardHook = new LowLevelKeyboardHook(_hookHealth);
            _keyboardHook.Install(OnKeyboardCaptured);
        }
    }

    // Caller holds _hookGate.
    private void DisposeInputHooks()
    {
        _mouseHook?.Dispose();
        _mouseHook = null;
        _keyboardHook?.Dispose();
        _keyboardHook = null;
    }

    /// <summary>
    /// Remove and install the low-level hooks again on the hook thread, the
    /// mouse hook only while <see cref="MouseCaptureOn"/>
    /// (<see cref="HookWatchdog"/>, when Windows removed them). Does nothing
    /// once the engine is disposed. The task does not complete while the
    /// hook thread is stuck; the watchdog bounds its wait.
    /// </summary>
    internal Task ReinstallHooksAsync()
    {
        if (_pump is not { } pump)
        {
            return Task.FromException(new ObjectDisposedException(nameof(InputEngine), "Input capture is not running."));
        }

        return pump.InvokeAsync(() =>
        {
            lock (_hookGate)
            {
                if (_disposed)
                {
                    return;
                }

                DisposeInputHooks();
                InstallInputHooks();
                _hookHealth.MarkInstalled();
            }
        });
    }

    /// <summary>
    /// Whether the hook thread answers within <paramref name="timeout"/>
    /// (the agent's liveness answer, #15; see
    /// <see cref="HookMessageThread.RespondsAsync"/>). <see langword="null"/>
    /// means input capture has not started.
    /// </summary>
    public async Task<bool?> HookThreadRespondsAsync(TimeSpan timeout) =>
        _pump is { } pump ? await pump.RespondsAsync(timeout).ConfigureAwait(false) : null;

    /// <summary>
    /// Replay a remote <see cref="InputEvent"/> on the local machine via
    /// <c>SendInput</c>. Safe to call while capture is active; the OS marks
    /// injected events with <c>LLMHF_INJECTED</c> so the hook can filter
    /// them and we don't feed our own injection back into the pipeline.
    /// Returns <see langword="false"/> when Windows rejected the input
    /// (locked workstation, secure desktop); never throws for that.
    /// </summary>
    public bool Inject(InputEvent evt) => _injector.Inject(evt);

    /// <summary>
    /// Clear the hook's modifier state and release every key and button
    /// still recorded as held (on this PC or on the peer that got the
    /// press). Call when the input desktop or the session changed: the
    /// low-level hooks see no input while the lock screen, a UAC prompt or
    /// the Ctrl+Alt+Del screen has it, so key-ups made there never reach
    /// them, and a stale Ctrl+Alt would turn the next F1 into a switch
    /// hotkey (#38). Desktop switches are detected here
    /// (<see cref="DesktopSwitchWatcher"/>); session changes come from the
    /// host. Logs <see cref="KvmLogEvents.InputStateReset"/>.
    /// </summary>
    /// <remarks>Safe from any thread. A modifier pressed at the very moment
    /// of the reset may be forgotten; it counts again on its next press.</remarks>
    public void ResetInputState(string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        var modifiers = _hotkeys.Modifiers;
        var modifiersWereDown = modifiers.Ctrl || modifiers.Alt || modifiers.Shift;
        modifiers.Reset();
        _gate?.ReleaseAll(reason);
        _logger.LogInformation(
            KvmLogEvents.InputStateReset,
            "Input state reset ({Reason}); stale modifiers cleared: {ModifiersWereDown}",
            reason,
            modifiersWereDown);
    }

    /// <summary>The mouse hook's sink; true swallows the event (internal for tests).</summary>
    internal bool OnMouseCapturedAbsorbing(LowLevelMouseEvent raw)
    {
        // Don't feed our own injected events back into the capture stream.
        if ((raw.Flags & NativeMethods.LLMHF_INJECTED) != 0)
        {
            return false;
        }

        // Edge detection only makes sense while the local machine owns the
        // cursor. When a remote owns, absorbed moves drift raw.X/Y toward
        // the virtual-desktop edge (the OS cursor is frozen), which would
        // fire a flood of spurious edge hits.
        var isMove = raw.WindowMessage == NativeMethods.WM_MOUSEMOVE;
        if (isMove && (_ownership is null || _ownership.IsLocal))
        {
            _edgeDetector.Observe(raw.X, raw.Y);
        }

        // Moves are by far the most frequent event and are either left to
        // Windows or measured from the park point, so no event is built from
        // the pixel position (#81). The owner is read after the edge check,
        // which may have switched it.
        if (isMove && _ownership is not null && _gate is not null)
        {
            var owner = _ownership.ActiveMachine;
            if (owner == _ownership.Self)
            {
                return false;
            }

            // Translate pt→delta→accumulator in MWB's "LastPos stays at park
            // center" style (see MouseWithoutBorders InputHook.cs MouseHookProc).
            ForwardRemoteMouseMove(raw, NanosNow(), owner);
            return true;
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
            return false;
        }

        // Ownership gate: local owner = pass through to OS, don't forward.
        // Remote owner = forward to the owner and absorb locally.
        // Unattached = legacy behaviour (forward everything unaddressed,
        // don't absorb — matches pre-gating behaviour for tests and
        // scripted setups).
        if (_ownership is null || _gate is null)
        {
            _ = _captured.Writer.TryWrite(evt);
            return false;
        }

        return _gate.Route(evt);
    }

    private void ForwardRemoteMouseMove(LowLevelMouseEvent raw, long ts, MachineId owner)
    {
        // The first hook event after an ownership switch still carries
        // the pre-switch cursor position (SetCursorPos from the
        // switcher hasn't propagated to the LL hook yet). Consume it
        // as a calibration sample and emit nothing.
        if (Interlocked.Exchange(ref _calibrateOnNextMove, 0) == 1)
        {
            return;
        }

        // We absorb WM_MOUSEMOVE (see caller: return true), so the OS
        // cursor stays frozen at _parkX/_parkY. Windows sets the LL
        // hook's pt to (frozen-cursor + this-event's-physical-delta),
        // so dx = raw.X - _parkX is the real physical delta for this
        // event, not an ever-drifting cumulative value. Accumulate
        // into a normalized 0..65535 position — this becomes the wire
        // value for both Native and Legacy (MWB) transports.
        var screen = ScreenConfiguration.Snapshot();
        var parkX = Volatile.Read(ref _parkX);
        var parkY = Volatile.Read(ref _parkY);
        var dxPx = raw.X - parkX;
        var dyPx = raw.Y - parkY;

        if (dxPx == 0 && dyPx == 0)
        {
            return;
        }

        var normDx = (int)((long)dxPx * CoordinateMapper.NormalizedMax
                           / Math.Max(1, screen.VirtualWidth));
        var normDy = (int)((long)dyPx * CoordinateMapper.NormalizedMax
                           / Math.Max(1, screen.VirtualHeight));

        var move = _remotePointer.Apply(normDx, normDy);
        if (move.EdgePush is { } direction && TryRemoteEdgeHit(direction, move))
        {
            // Ownership moved (home or to the next peer); this delta
            // belongs to nobody.
            return;
        }

        _ = _captured.Writer.TryWrite(new MouseMoveEvent
        {
            Origin = _selfId,
            Target = owner,   // None only in ALL PC mode
            TimestampUnixNs = ts,
            DeltaX = 0,
            DeltaY = 0,
            Absolute = true,
            VirtualX = move.X,
            VirtualY = move.Y,
        });
    }

    // Same 100 ms throttle as EdgeDetector, so holding the mouse against a
    // remote edge with no (reachable) neighbour does not hammer the switcher.
    private bool TryRemoteEdgeHit(MachineMatrix.Direction direction, RemoteMove move)
    {
        if (_switcher is null)
        {
            return false;
        }

        var now = Environment.TickCount64;
        if (now - _lastRemoteEdgeHitMs < (long)EdgeDetector.MinHitInterval.TotalMilliseconds)
        {
            return false;
        }

        _lastRemoteEdgeHitMs = now;
        var perpendicular = direction is MachineMatrix.Direction.Left or MachineMatrix.Direction.Right
            ? move.Y
            : move.X;
        return _switcher.OnRemoteEdgeHit(direction, perpendicular);
    }

    private bool OnKeyboardCaptured(LowLevelKeyboardEvent raw)
    {
        if ((raw.Flags & NativeMethods.LLKHF_INJECTED) != 0)
        {
            return false;
        }

        // Hotkey processor runs first so Ctrl+Alt+F1 is absorbed before
        // it reaches the foreground window, regardless of ownership.
        if (_hotkeys.HandleKey(raw))
        {
            return true;
        }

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

        if (_ownership is null || _gate is null)
        {
            _ = _captured.Writer.TryWrite(evt);
            return false;
        }

        return _gate.Route(evt);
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
        _watchdog?.Dispose();
        if (_ownership is not null && _ownershipSwitchedHandler is not null)
        {
            _ownership.Switched -= _ownershipSwitchedHandler;
        }

        _gate?.Dispose();
        if (_switcher is not null)
        {
            _switcher.RemoteEntered -= OnRemoteEntered;
        }
        lock (_hookGate)
        {
            DisposeInputHooks();
        }

        _desktopSwitch?.Dispose();
        _pump?.Dispose();
        _captured.Writer.TryComplete();
    }
}
