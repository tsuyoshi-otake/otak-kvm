using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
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
/// <item>Parks the local cursor in the center of the virtual desktop so
///       the user's physical mouse keeps moving without hitting another
///       edge; Windows still delivers move events via
///       <see cref="LowLevelMouseHook"/>, which
///       <see cref="InputEngine"/> forwards.</item>
/// </list>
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
    private readonly ILogger _logger;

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
    public MachineSwitcher(
        CursorOwnership ownership,
        Func<MachineMatrix> matrixProvider,
        Action<MachineFocusEvent>? sendRemote = null,
        Action<(int x, int y)>? parkLocalCursor = null,
        ILogger? logger = null,
        EasyMouseState? easyMouse = null)
    {
        _ownership = ownership ?? throw new ArgumentNullException(nameof(ownership));
        _matrixProvider = matrixProvider ?? throw new ArgumentNullException(nameof(matrixProvider));
        _sendRemote = sendRemote;
        _parkLocalCursor = parkLocalCursor;
        _logger = logger ?? NullLogger.Instance;
        EasyMouse = easyMouse;
    }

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
    /// Handle an edge-hit. If the matrix has a neighbour in the given
    /// direction AND it is not us, switch focus.
    /// </summary>
    public bool OnEdgeHit(EdgeHitInfo hit)
    {
        if (EasyMouse is not null && !EasyMouse.IsSwitchAllowed())
        {
            return false;
        }

        var matrix = _matrixProvider();
        var neighbour = matrix.GetNeighbour(_ownership.Self, hit.Direction);
        if (neighbour == MachineId.None || neighbour == _ownership.Self)
        {
            return false;
        }

        return SwitchTo(neighbour, CalculateEntryPoint(hit));
    }

    /// <summary>
    /// Handle a hotkey-driven switch (Ctrl+Alt+F1..F4). Uses reading-order
    /// indexing on the matrix: F1=slot 0, F2=slot 1, ...
    /// </summary>
    public bool SwitchToIndex(int index)
    {
        var matrix = _matrixProvider();
        var target = matrix.GetByIndex(index);
        if (target == MachineId.None || target == _ownership.Self)
        {
            // F1 → self → reclaim local.
            if (target == _ownership.Self)
            {
                return SwitchTo(_ownership.Self, null);
            }

            return false;
        }

        return SwitchTo(target, null);
    }

    /// <summary>
    /// Reclaim focus to the local machine. Used when a remote peer
    /// completes its edge-crossing back home, or when the user hits the
    /// self-slot hotkey.
    /// </summary>
    public bool ReturnLocal() => SwitchTo(_ownership.Self, null);

    /// <summary>
    /// MWB "ALL PC mode" — switch into broadcast ownership. Every
    /// captured event fans out to all peers via
    /// <see cref="MachineId.None"/>. Second call reverts to local.
    /// </summary>
    public bool ToggleAllPcMode()
    {
        if (_ownership.ActiveMachine == MachineId.None)
        {
            return SwitchTo(_ownership.Self, null);
        }

        return SwitchTo(MachineId.None, null);
    }

    private bool SwitchTo(MachineId target, (int nx, int ny)? entry)
    {
        var previous = _ownership.SwitchTo(target);
        if (previous == target)
        {
            return false;
        }

        _logger.LogInformation(
            "Cursor ownership: 0x{From:X8} → 0x{To:X8}",
            previous.Value, target.Value);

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
            ParkLocalCursorToCenter();

            if (HideCursorWhenRemote && previous == _ownership.Self)
            {
                CursorParker.HideCursor();
            }
        }
        else if (previous != _ownership.Self && HideCursorWhenRemote)
        {
            CursorParker.ShowCursor();
        }

        return true;
    }

    private static (int nx, int ny) CalculateEntryPoint(EdgeHitInfo hit)
    {
        // Map the exit coordinate on one axis to a normalized entry
        // coordinate on the *opposite* edge of the target's screen.
        var (ny, nx) = (32768, 32768);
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
        pctOf65535 = Math.Clamp(pctOf65535, 0, 65535);

        return hit.Direction switch
        {
            MachineMatrix.Direction.Left => (65000, pctOf65535),   // enter from right edge
            MachineMatrix.Direction.Right => (500, pctOf65535),    // enter from left edge
            MachineMatrix.Direction.Up => (pctOf65535, 65000),     // enter from bottom edge
            MachineMatrix.Direction.Down => (pctOf65535, 500),     // enter from top edge
            _ => (32768, 32768),
        };
    }

    private void ParkLocalCursorToCenter()
    {
        if (_parkLocalCursor is null)
        {
            return;
        }

        try
        {
            var screen = ScreenConfiguration.Snapshot();
            _parkLocalCursor((
                screen.VirtualLeft + screen.VirtualWidth / 2,
                screen.VirtualTop + screen.VirtualHeight / 2));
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
