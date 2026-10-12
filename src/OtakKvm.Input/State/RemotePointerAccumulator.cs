using OtakKvm.Core;
using OtakKvm.Input.Injection;

namespace OtakKvm.Input.State;

/// <summary>
/// Position of the cursor on the remote machine that currently owns input,
/// in normalized 0..<see cref="CoordinateMapper.NormalizedMax"/> space (the
/// wire unit of both transports). While a remote owns input the local
/// cursor is frozen at the park point, so this is the only record of where
/// the remote cursor is — and the only way to notice the user pushing past
/// the remote screen's edge to come back (MWB detects that on the
/// controlling machine too).
/// </summary>
/// <remarks>
/// Written by the hook thread; <see cref="Reset"/> may come from whichever
/// thread switches ownership, hence the lock.
/// </remarks>
public sealed class RemotePointerAccumulator
{
    public const int Center = CoordinateMapper.NormalizedMax / 2;

    private readonly object _gate = new();
    private int _x = Center;
    private int _y = Center;

    public (int X, int Y) Position
    {
        get { lock (_gate) { return (_x, _y); } }
    }

    /// <summary>Place the remote cursor (clamped to the screen).</summary>
    public void Reset(int x = Center, int y = Center)
    {
        lock (_gate)
        {
            _x = Math.Clamp(x, 0, CoordinateMapper.NormalizedMax);
            _y = Math.Clamp(y, 0, CoordinateMapper.NormalizedMax);
        }
    }

    /// <summary>
    /// Move by a normalized delta, clamped to the remote screen. When the
    /// move heads outward and ends on that boundary, the result names the
    /// edge — the remote-side equivalent of <see cref="EdgeDetector"/>
    /// seeing the local cursor on the last pixel. Horizontal edges win over
    /// vertical ones, matching <see cref="EdgeDetector"/>.
    /// </summary>
    public RemoteMove Apply(int dx, int dy)
    {
        lock (_gate)
        {
            _x = Math.Clamp(_x + dx, 0, CoordinateMapper.NormalizedMax);
            _y = Math.Clamp(_y + dy, 0, CoordinateMapper.NormalizedMax);

            MachineMatrix.Direction? push = null;
            if (dx < 0 && _x == 0)
            {
                push = MachineMatrix.Direction.Left;
            }
            else if (dx > 0 && _x == CoordinateMapper.NormalizedMax)
            {
                push = MachineMatrix.Direction.Right;
            }
            else if (dy < 0 && _y == 0)
            {
                push = MachineMatrix.Direction.Up;
            }
            else if (dy > 0 && _y == CoordinateMapper.NormalizedMax)
            {
                push = MachineMatrix.Direction.Down;
            }

            return new RemoteMove(_x, _y, push);
        }
    }
}

/// <param name="X">New normalized X.</param>
/// <param name="Y">New normalized Y.</param>
/// <param name="EdgePush">Edge the move pushed against, or null.</param>
public readonly record struct RemoteMove(int X, int Y, MachineMatrix.Direction? EdgePush);
