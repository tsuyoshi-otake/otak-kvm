using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.Interop;
using OtakKvm.Input.State;

namespace OtakKvm.Input.Switching;

/// <summary>
/// Owns the "which machine currently sees my mouse" decision. Sits
/// between <see cref="EdgeDetector"/> (raises edge hits) and
/// <c>PacketRouter</c> (dispatches remote events). When the active
/// machine changes, <see cref="MachineSwitcher"/>:
///
/// <list type="bullet">
/// <item>Updates <see cref="CursorOwnership"/>.</item>
/// <item>Fires a <see cref="MachineFocusEvent"/> for Native peers so the
///       receiver warps its cursor to the entry point.</item>
/// <item>Parks the local cursor in the center of the primary monitor
///       (<see cref="MonitorLayoutExtensions.ParkPoint"/>) so the user's
///       physical mouse keeps moving without hitting another edge; Windows
///       still delivers move events via <see cref="LowLevelMouseHook"/>,
///       which <see cref="InputEngine"/> forwards.</item>
/// </list>
///
/// An edge push while a mouse button is held on the machine that owns the
/// input (a drag) does not switch (#37): the switch would release the
/// button on that machine and drop whatever was being dragged at the edge.
///
/// Mirrors the essence of MWB's <c>Core/MachineStuff.SwitchToMachine</c>
/// (<c>Core/MachineStuff.cs:203-425</c>).
/// </summary>
public sealed class MachineSwitcher
{
    private readonly CursorOwnership _ownership;
    private readonly Func<MachineMatrix> _matrixProvider;
    private readonly Action<MachineFocusEvent>? _sendRemote;
    private readonly Action<(int x, int y)>? _parkLocalCursor;
    private readonly Func<MachineId, bool>? _isReachable;
    private readonly Func<ScreenConfiguration> _screenProvider;
    private readonly IMonitorLayout _monitors;
    private readonly Func<MachineId, bool>? _isButtonHeld;
    private readonly Action<bool> _setCursorHidden;
    private readonly ILogger _logger;

    // Serializes every ownership change with its side effects (focus event,
    // park, cursor visibility, post-commit re-check) and the session-loss
    // check-then-return, so a return racing a switch can neither leave the
    // cursor hidden while local nor act on an owner it did not observe.
    // Re-entered by the post-commit re-check's ReturnLocal on the same thread.
    private readonly object _switchGate = new();

    // Cursor visibility last applied through _setCursorHidden; guarded by _switchGate.
    private bool _cursorHidden;

    // Refusal log dedupe: first refusal of a (target, reason) streak is logged,
    // the rest are counted and reported once per window or when a switch
    // commits (streak over). Keys are bounded by matrix size x reasons.
    private readonly LogRateLimiter<(MachineId Target, SwitchRefusalReason Reason)> _refusalGate;
    private long _committedSwitches;
    private long _refusedAttempts;

    /// <summary>Why a switch attempt did not happen; carried on the refusal log lines.</summary>
    private enum SwitchRefusalReason
    {
        NoLiveSession,
        EasyMouseBlocked,
        NoNeighbour,
        NoMatrixSlot,

        /// <summary>The edge has machines beyond it, but none with a live session (#11).</summary>
        NoLiveNeighbour,

        /// <summary>A mouse button is held on the machine that owns the input: a drag (#37).</summary>
        MouseButtonHeld,
    }

    /// <summary>
    /// Pixels inside the local monitor's edges where the cursor lands when
    /// control comes back from a remote, so the landing spot does not
    /// immediately count as an edge hit again.
    /// </summary>
    public const int LocalEntryInsetPx = 10;

    /// <summary>
    /// Construct a switcher.
    /// </summary>
    /// <param name="ownership">Shared cursor ownership state.</param>
    /// <param name="matrixProvider">
    /// Snapshot source for the machine matrix — invoked per switch so
    /// hot-reloads apply without rebuilding the switcher.
    /// </param>
    /// <param name="sendRemote">
    /// Invoked with a <see cref="MachineFocusEvent"/> that should be
    /// pushed to the target peer. Null = offline/unit test.
    /// </param>
    /// <param name="parkLocalCursor">
    /// Callback that moves the physical cursor to the given pixel
    /// coordinate. Null = no-op (unit tests).
    /// </param>
    /// <param name="isReachable">
    /// Whether a remote id currently has a live session (the router's
    /// registry). Switches to unreachable ids are refused — otherwise all
    /// input would be absorbed and sent nowhere. Null = every id counts as
    /// reachable.
    /// </param>
    /// <param name="screenProvider">
    /// Virtual-desktop snapshot source; defaults to the live screen.
    /// </param>
    /// <param name="timeProvider">
    /// Clock for the refusal log rate limit; defaults to the system clock.
    /// </param>
    /// <param name="setCursorHidden">
    /// Applies local cursor visibility (true = hide); invoked only when the
    /// visibility derived from ownership changes. Defaults to
    /// <see cref="CursorParker"/>.
    /// </param>
    /// <param name="monitors">
    /// Where the monitors are, for the park point and the landing spot;
    /// defaults to <see cref="Win32MonitorLayout"/>.
    /// </param>
    /// <param name="isButtonHeld">
    /// Whether a mouse button pressed through this machine's hook is still
    /// held on the given machine (<see cref="InputEngine.IsMouseButtonHeldOn"/>).
    /// Edge pushes are refused while it is true for the owner. Null = never
    /// held.
    /// </param>
    public MachineSwitcher(
        CursorOwnership ownership,
        Func<MachineMatrix> matrixProvider,
        Action<MachineFocusEvent>? sendRemote = null,
        Action<(int x, int y)>? parkLocalCursor = null,
        ILogger? logger = null,
        EasyMouseState? easyMouse = null,
        Func<MachineId, bool>? isReachable = null,
        Func<ScreenConfiguration>? screenProvider = null,
        TimeProvider? timeProvider = null,
        Action<bool>? setCursorHidden = null,
        IMonitorLayout? monitors = null,
        Func<MachineId, bool>? isButtonHeld = null)
    {
        _ownership = ownership ?? throw new ArgumentNullException(nameof(ownership));
        _matrixProvider = matrixProvider ?? throw new ArgumentNullException(nameof(matrixProvider));
        _sendRemote = sendRemote;
        _parkLocalCursor = parkLocalCursor;
        _isReachable = isReachable;
        _screenProvider = screenProvider ?? ScreenConfiguration.Snapshot;
        _monitors = monitors ?? Win32MonitorLayout.Instance;
        _isButtonHeld = isButtonHeld;
        _setCursorHidden = setCursorHidden ?? (hidden =>
        {
            if (hidden)
            {
                CursorParker.HideCursor();
            }
            else
            {
                CursorParker.ShowCursor();
            }
        });
        _logger = logger ?? NullLogger.Instance;
        _refusalGate = new LogRateLimiter<(MachineId, SwitchRefusalReason)>(PacketRouter.DefaultLogWindow, timeProvider);
        EasyMouse = easyMouse;
    }

    /// <summary>Switches that changed the owner and stayed changed (diagnostic counter).</summary>
    public long CommittedSwitches => Interlocked.Read(ref _committedSwitches);

    /// <summary>
    /// Switch attempts that did not happen: no live session, Easy Mouse off,
    /// no matrix neighbour or slot, a drag. Edge pushes at a screen edge without a
    /// neighbour count too, so this is a rate, not an error count.
    /// </summary>
    public long RefusedAttempts => Interlocked.Read(ref _refusedAttempts);

    /// <summary>
    /// Report refusal counts that were swallowed by the log dedupe. With
    /// <paramref name="force"/> false only streaks whose window elapsed are
    /// reported; true reports every pending streak.
    /// </summary>
    public void FlushSuppressedLogs(bool force = false) =>
        _refusalGate.Drain(
            report => LogSuppressedRefusals(report.Key.Target, report.Key.Reason, report.Suppressed),
            force);

    /// <summary>
    /// Raised after ownership moved to a remote machine through an edge,
    /// with the normalized point where its cursor enters. Lets the input
    /// engine start its remote-pointer tracking there instead of at the
    /// screen center.
    /// </summary>
    public event Action<MachineId, (int X, int Y)>? RemoteEntered;

    /// <summary>
    /// Optional Easy Mouse gate. When null, all edge hits are honoured.
    /// When non-null, only edge hits that pass
    /// <see cref="EasyMouseState.IsSwitchAllowed"/> trigger a switch.
    /// Hotkey-driven switches (<see cref="SwitchToIndex"/>) bypass this.
    /// </summary>
    public EasyMouseState? EasyMouse { get; }

    /// <summary>
    /// MWB "Hide mouse at screen edge" — when true, the local cursor is
    /// hidden while a remote machine owns input and restored on return.
    /// </summary>
    public bool HideCursorWhenRemote { get; set; }

    /// <summary>
    /// Handle an edge-hit: switch to the first machine with a live session
    /// in the given direction, passing over empty slots and peers without
    /// one (<see cref="MachineMatrix.FindNeighbour"/>, #11). Refused while
    /// a mouse button is held on this machine (#37).
    /// </summary>
    public bool OnEdgeHit(EdgeHitInfo hit)
    {
        if (EasyMouse is not null && !EasyMouse.IsSwitchAllowed())
        {
            Refuse(MachineId.None, SwitchTrigger.Edge, SwitchRefusalReason.EasyMouseBlocked);
            return false;
        }

        var matrix = _matrixProvider();
        var neighbour = matrix.FindNeighbour(_ownership.Self, hit.Direction, IsUsableNeighbour, out var skipped);
        if (neighbour == MachineId.None || neighbour == _ownership.Self)
        {
            RefuseEdge(skipped, SwitchTrigger.Edge);
            return false;
        }

        if (IsButtonHeld(_ownership.Self))
        {
            Refuse(neighbour, SwitchTrigger.Edge, SwitchRefusalReason.MouseButtonHeld);
            return false;
        }

        return SwitchTo(neighbour, CalculateEntryPoint(hit), SwitchTrigger.Edge);
    }

    /// <summary>
    /// Handle a push past the edge of the <i>remote</i> screen that
    /// currently owns input (detected by the input engine's remote-pointer
    /// tracking). The first usable machine past the active one in that
    /// direction decides (<see cref="MachineMatrix.FindNeighbour"/>; empty
    /// slots and peers without a session are passed over, #11): self →
    /// control comes home and the local cursor lands on the matching edge;
    /// another reachable peer → switch to it; nothing → stay. Refused while
    /// a mouse button is held on the active machine (#37).
    /// </summary>
    /// <param name="perpendicular">
    /// Normalized remote cursor coordinate along the edge (Y for left/right,
    /// X for up/down), carried over to the entry point.
    /// </param>
    public bool OnRemoteEdgeHit(MachineMatrix.Direction direction, int perpendicular)
    {
        // The decision is relative to the owner read here; hold the switch
        // gate so it cannot change before the switch commits.
        lock (_switchGate)
        {
            return OnRemoteEdgeHitLocked(direction, perpendicular);
        }
    }

    private bool OnRemoteEdgeHitLocked(MachineMatrix.Direction direction, int perpendicular)
    {
        var active = _ownership.ActiveMachine;
        if (active == _ownership.Self || active == MachineId.None)
        {
            return false;
        }

        if (EasyMouse is not null && !EasyMouse.IsSwitchAllowed())
        {
            Refuse(MachineId.None, SwitchTrigger.RemoteEdge, SwitchRefusalReason.EasyMouseBlocked);
            return false;
        }

        var neighbour = _matrixProvider().FindNeighbour(active, direction, IsUsableNeighbour, out var skipped);
        if (neighbour == MachineId.None)
        {
            RefuseEdge(skipped, SwitchTrigger.RemoteEdge);
            return false;
        }

        if (IsButtonHeld(active))
        {
            Refuse(neighbour, SwitchTrigger.RemoteEdge, SwitchRefusalReason.MouseButtonHeld);
            return false;
        }

        if (neighbour == _ownership.Self)
        {
            if (!SwitchTo(_ownership.Self, null, SwitchTrigger.RemoteEdge))
            {
                return false;
            }

            LogRemoteEdgePush(active, direction, neighbour, "ReturnLocal");
            PlaceLocalCursorAtEntry(direction, perpendicular);
            return true;
        }

        if (!SwitchTo(neighbour, EntryOnOppositeEdge(direction, perpendicular), SwitchTrigger.RemoteEdge))
        {
            return false;
        }

        LogRemoteEdgePush(active, direction, neighbour, "MoveOn");
        return true;
    }

    /// <summary>
    /// Handle a hotkey-driven switch (Ctrl+Alt+F1..F4). Uses reading-order
    /// indexing on the matrix: F1=slot 0, F2=slot 1, ...
    /// </summary>
    public bool SwitchToIndex(int index, SwitchTrigger trigger = SwitchTrigger.Hotkey)
    {
        var matrix = _matrixProvider();
        var target = matrix.GetByIndex(index);
        if (target == MachineId.None || target == _ownership.Self)
        {
            // F1 → self → reclaim local.
            if (target == _ownership.Self)
            {
                return SwitchTo(_ownership.Self, null, trigger);
            }

            Refuse(MachineId.None, trigger, SwitchRefusalReason.NoMatrixSlot);
            return false;
        }

        return SwitchTo(target, null, trigger);
    }

    /// <summary>
    /// Move the input to <paramref name="target"/> (this machine or a peer
    /// with a live session), whether or not it has a matrix slot. Used by
    /// the service API. A peer without a live session is refused, as on
    /// every other path.
    /// </summary>
    /// <returns>True when ownership changed; false when it was refused or
    /// <paramref name="target"/> already owned the input.</returns>
    /// <exception cref="ArgumentException"><paramref name="target"/> is
    /// <see cref="MachineId.None"/>; ALL PC mode has <see cref="ToggleAllPcMode"/>.</exception>
    public bool SwitchToMachine(MachineId target, SwitchTrigger trigger = SwitchTrigger.Api)
    {
        if (target == MachineId.None)
        {
            throw new ArgumentException("Use ToggleAllPcMode for ALL PC mode.", nameof(target));
        }

        return SwitchTo(target, null, trigger);
    }

    /// <summary>
    /// Reclaim focus to the local machine. Used when a remote peer
    /// completes its edge-crossing back home, or when the user hits the
    /// self-slot hotkey.
    /// </summary>
    /// <param name="trigger">Diagnostics only: what asked for the return.</param>
    public bool ReturnLocal(SwitchTrigger trigger = SwitchTrigger.Unspecified) =>
        SwitchTo(_ownership.Self, null, trigger);

    /// <summary>
    /// Return control to this machine if — and only if — <paramref name="id"/>
    /// still owns input and has no live session. The check and the return
    /// are one step with respect to every other switch, so a late loss
    /// notice for a session that was already replaced under the same id, or
    /// one that arrives after the user moved on to another machine, does
    /// not pull control away from a healthy owner.
    /// </summary>
    /// <returns>True when control was returned.</returns>
    public bool ReturnLocalIfUnreachable(MachineId id, SwitchTrigger trigger = SwitchTrigger.SessionLoss)
    {
        lock (_switchGate)
        {
            if (_ownership.ActiveMachine != id || !IsRemote(id) || IsReachable(id))
            {
                return false;
            }

            return SwitchTo(_ownership.Self, null, trigger);
        }
    }

    /// <summary>
    /// MWB "ALL PC mode" — switch into broadcast ownership. Every
    /// captured event fans out to all peers via
    /// <see cref="MachineId.None"/>. Second call reverts to local.
    /// </summary>
    public bool ToggleAllPcMode(SwitchTrigger trigger = SwitchTrigger.Hotkey)
    {
        lock (_switchGate)
        {
            if (_ownership.ActiveMachine == MachineId.None)
            {
                return SwitchTo(_ownership.Self, null, trigger);
            }

            return SwitchTo(MachineId.None, null, trigger);
        }
    }

    private bool IsRemote(MachineId id) => id != _ownership.Self && id != MachineId.None;

    private bool IsReachable(MachineId id) => _isReachable is null || _isReachable(id);

    private bool IsButtonHeld(MachineId id) => _isButtonHeld is not null && _isButtonHeld(id);

    // An edge leads to this machine or to a peer with a live session; the
    // switch itself checks the peer again under the gate.
    private bool IsUsableNeighbour(MachineId id) => id == _ownership.Self || IsReachable(id);

    // Nothing usable past the edge: name the nearest offline machine when
    // there was one, so a refusal shows why the cursor stayed.
    private void RefuseEdge(MachineId skipped, SwitchTrigger trigger)
    {
        if (skipped == MachineId.None)
        {
            Refuse(MachineId.None, trigger, SwitchRefusalReason.NoNeighbour);
        }
        else
        {
            Refuse(skipped, trigger, SwitchRefusalReason.NoLiveNeighbour);
        }
    }

    private bool SwitchTo(MachineId target, (int nx, int ny)? entry, SwitchTrigger trigger)
    {
        lock (_switchGate)
        {
            return SwitchToLocked(target, entry, trigger);
        }
    }

    private bool SwitchToLocked(MachineId target, (int nx, int ny)? entry, SwitchTrigger trigger)
    {
        if (IsRemote(target) && !IsReachable(target))
        {
            Refuse(target, trigger, SwitchRefusalReason.NoLiveSession);
            return false;
        }

        var previous = _ownership.SwitchTo(target);
        if (previous == target)
        {
            if (_logger.IsEnabled(LogLevel.Trace))
            {
                _logger.LogTrace(
                    KvmLogEvents.SwitchNoChange,
                    "Switch to {Target} via {Trigger} is a no-op: already the owner", target, trigger);
            }

            return false;
        }

        _logger.LogInformation(
            KvmLogEvents.OwnershipChanged,
            "Cursor ownership {From} -> {To} ({Cause})", previous, target, trigger);

        if (target != _ownership.Self)
        {
            // Send a focus event so the remote warps its cursor.
            var focus = new MachineFocusEvent
            {
                Origin = _ownership.Self,
                Target = target,
                TimestampUnixNs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
                EntryX = entry?.nx ?? 32768,
                EntryY = entry?.ny ?? 32768,
            };
            _sendRemote?.Invoke(focus);

            // Park our physical cursor so the user's next move event
            // lands somewhere benign (MWB: center of primary monitor).
            ParkLocalCursor();
            ApplyCursorVisibility();

            if (entry is { } point)
            {
                RemoteEntered?.Invoke(target, point);
            }

            // The session can drop between the reachability check and the
            // ownership write. Its PeerDetached handler then saw the old
            // owner and did nothing, so re-check after committing; the
            // router forgets a peer before PeerDetached is raised, so one
            // of the two always sees the other's write.
            if (IsRemote(target) && !IsReachable(target))
            {
                _logger.LogWarning(
                    KvmLogEvents.SwitchDecision,
                    "Switch to {Target} from {Previous} via {Trigger}: {Result}; returning to local",
                    target, previous, trigger, "RevertedSessionDropped");
                ReturnLocal(SwitchTrigger.Revert);
                return false;
            }
        }
        else
        {
            ApplyCursorVisibility();
        }

        Interlocked.Increment(ref _committedSwitches);
        _logger.LogInformation(
            KvmLogEvents.SwitchDecision,
            "Switch to {Target} from {Previous} via {Trigger}: {Result}", target, previous, trigger, "Committed");

        // A committed switch ends any refusal streak: report what the dedupe swallowed.
        FlushSuppressedLogs(force: true);
        return true;
    }

    // Visibility follows the current owner instead of being toggled per
    // transition, so Hide and Show stay paired whatever order switches
    // commit in. Caller holds _switchGate.
    private void ApplyCursorVisibility()
    {
        var hide = HideCursorWhenRemote && _ownership.ActiveMachine != _ownership.Self;
        if (hide == _cursorHidden)
        {
            return;
        }

        _setCursorHidden(hide);
        _cursorHidden = hide;
    }

    private void Refuse(MachineId target, SwitchTrigger trigger, SwitchRefusalReason reason)
    {
        Interlocked.Increment(ref _refusedAttempts);
        var gate = _refusalGate.Check((target, reason));
        if (!gate.Emit)
        {
            return;
        }

        _logger.Log(
            RefusalLevel(reason),
            KvmLogEvents.SwitchRefused,
            "Switch to {Target} via {Trigger} refused: {Reason} ({Suppressed} earlier refusal(s) not logged)",
            target, trigger, reason, gate.Suppressed);
    }

    private void LogSuppressedRefusals(MachineId target, SwitchRefusalReason reason, long suppressed) =>
        _logger.Log(
            RefusalLevel(reason),
            KvmLogEvents.SwitchRefusalsSuppressed,
            "{Suppressed} further refusal(s) of switch to {Target} not logged: {Reason}",
            suppressed, target, reason);

    // A missing session the user asked for (hotkey, API, a peer that dropped
    // while chosen) is a fault worth seeing at the default level; the other
    // refusals are normal operation (cursor resting on an edge, Easy Mouse off,
    // an offline PC beyond an edge, #11, a drag reaching an edge, #37).
    private static LogLevel RefusalLevel(SwitchRefusalReason reason) =>
        reason == SwitchRefusalReason.NoLiveSession ? LogLevel.Information : LogLevel.Debug;

    private void LogRemoteEdgePush(MachineId active, MachineMatrix.Direction direction, MachineId neighbour, string action) =>
        _logger.LogDebug(
            KvmLogEvents.RemoteEdgePush,
            "Remote edge push on {Active} toward {Direction} (neighbour {Neighbour}): {Action}",
            active, direction, neighbour, action);

    private static (int nx, int ny) EntryOnOppositeEdge(MachineMatrix.Direction direction, int perpendicular)
    {
        var along = Math.Clamp(perpendicular, 0, 65535);
        return direction switch
        {
            MachineMatrix.Direction.Left => (65000, along),
            MachineMatrix.Direction.Right => (500, along),
            MachineMatrix.Direction.Up => (along, 65000),
            MachineMatrix.Direction.Down => (along, 500),
            _ => (32768, 32768),
        };
    }

    /// <summary>
    /// Leaving the remote through its <paramref name="direction"/> edge
    /// enters this screen through the opposite edge, at the same relative
    /// position along it, on the monitor nearest that point and at least
    /// <see cref="LocalEntryInsetPx"/> inside its edges (#37: in an L or a
    /// step part of the edge has no monitor).
    /// </summary>
    private void PlaceLocalCursorAtEntry(MachineMatrix.Direction direction, int perpendicular)
    {
        if (_parkLocalCursor is null)
        {
            return;
        }

        try
        {
            var screen = _screenProvider();
            var along = Math.Clamp(perpendicular, 0, 65535);
            var px = screen.VirtualLeft + (int)((long)along * Math.Max(1, screen.VirtualWidth - 1) / 65535);
            var py = screen.VirtualTop + (int)((long)along * Math.Max(1, screen.VirtualHeight - 1) / 65535);
            (int X, int Y)? edge = direction switch
            {
                MachineMatrix.Direction.Left => (screen.VirtualRight - 1, py),
                MachineMatrix.Direction.Right => (screen.VirtualLeft, py),
                MachineMatrix.Direction.Up => (px, screen.VirtualBottom - 1),
                MachineMatrix.Direction.Down => (px, screen.VirtualTop),
                _ => null,
            };
            _parkLocalCursor(edge is { } e
                ? _monitors.NearestTo(e.X, e.Y).ClampInside(e.X, e.Y, LocalEntryInsetPx)
                : _monitors.ParkPoint());
        }
        catch
        {
            // Screen enumeration is best-effort.
        }
    }

    private static (int nx, int ny) CalculateEntryPoint(EdgeHitInfo hit)
    {
        // Map the exit coordinate on one axis to a normalized entry
        // coordinate on the *opposite* edge of the target's screen.
        var perpendicular = hit.Direction switch
        {
            MachineMatrix.Direction.Left or MachineMatrix.Direction.Right => hit.PixelY,
            _ => hit.PixelX,
        };
        var span = hit.Direction switch
        {
            MachineMatrix.Direction.Left or MachineMatrix.Direction.Right
                => Math.Max(1, hit.Screen.VirtualHeight),
            _ => Math.Max(1, hit.Screen.VirtualWidth),
        };
        var origin = hit.Direction switch
        {
            MachineMatrix.Direction.Left or MachineMatrix.Direction.Right
                => hit.Screen.VirtualTop,
            _ => hit.Screen.VirtualLeft,
        };
        var pctOf65535 = (int)((long)(perpendicular - origin) * 65535 / span);
        return EntryOnOppositeEdge(hit.Direction, pctOf65535);
    }

    private void ParkLocalCursor()
    {
        if (_parkLocalCursor is null)
        {
            return;
        }

        try
        {
            _parkLocalCursor(_monitors.ParkPoint());
        }
        catch
        {
            // Screen enumeration is best-effort.
        }
    }
}

/// <summary>
/// Wraps <c>SetCursorPos</c> + <c>ShowCursor</c> for production callers —
/// separate from <see cref="MachineSwitcher"/> so unit tests don't drag
/// the Win32 interop in.
/// </summary>
public static class CursorParker
{
    private static int _hideDepth;

    public static void SetCursorPosPx(int x, int y)
    {
        NativeMethods.SetCursorPos(x, y);
    }

    /// <summary>
    /// Hide the cursor (refcounted internally, matching Win32's
    /// <c>ShowCursor</c> behaviour). Call <see cref="ShowCursor"/> to
    /// pair. MWB hides the cursor while a remote machine owns input so
    /// the user's own display doesn't show a stale arrow.
    /// </summary>
    public static void HideCursor()
    {
        if (Interlocked.Increment(ref _hideDepth) == 1)
        {
            NativeMethods.ShowCursor(false);
        }
    }

    public static void ShowCursor()
    {
        if (Interlocked.Decrement(ref _hideDepth) == 0)
        {
            NativeMethods.ShowCursor(true);
        }

        if (_hideDepth < 0)
        {
            Interlocked.Exchange(ref _hideDepth, 0);
        }
    }
}
