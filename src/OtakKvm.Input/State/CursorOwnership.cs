using OtakKvm.Core;

namespace OtakKvm.Input.State;

/// <summary>
/// Tracks which machine currently owns the cursor. Exactly one machine
/// holds ownership at a time — either this host (<see cref="IsLocal"/>
/// true) or a remote peer. <see cref="MachineId.None"/> is the "ALL PC
/// mode" sentinel used by Phase B to broadcast input to every peer.
/// </summary>
/// <remarks>
/// Thread-safe: <see cref="SwitchTo"/> uses a lock so the state machine
/// plus the <see cref="Switched"/> event fire atomically.
/// </remarks>
public sealed class CursorOwnership
{
    private readonly object _gate = new();
    private readonly MachineId _self;
    private MachineId _active;

    public CursorOwnership(MachineId self)
    {
        _self = self;
        _active = self;
    }

    public MachineId Self => _self;

    public MachineId ActiveMachine
    {
        get { lock (_gate) { return _active; } }
    }

    public bool IsLocal
    {
        get { lock (_gate) { return _active == _self; } }
    }

    /// <summary>Fires (from, to) whenever the active machine changes.</summary>
    public event Action<MachineId, MachineId>? Switched;

    /// <summary>
    /// Switch to <paramref name="target"/>. No-op if already active.
    /// Returns the previous owner (same as new if no change).
    /// </summary>
    public MachineId SwitchTo(MachineId target)
    {
        MachineId previous;
        bool fire;
        lock (_gate)
        {
            previous = _active;
            if (_active == target)
            {
                return previous;
            }

            _active = target;
            fire = true;
        }

        if (fire)
        {
            Switched?.Invoke(previous, target);
        }

        return previous;
    }
}
