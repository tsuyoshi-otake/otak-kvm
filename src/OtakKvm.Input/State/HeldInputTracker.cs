using OtakKvm.Core;

namespace OtakKvm.Input.State;

/// <summary>
/// Remembers which keys and mouse buttons are held down and which machine
/// each press belongs to. A release goes to the machine that saw the press,
/// and an ownership switch can release everything the previous owner still
/// holds, so no machine is left with a key or button stuck down.
/// </summary>
/// <remarks>
/// Thread-safe: the hook thread records presses while a switch may run on
/// another thread (IPC, session loss). The destination is decided and
/// recorded under one lock, so a press recorded after a switch took the
/// previous owner's keys still has its release sent to that owner.
/// Wheel and move events are not tracked; they go to the current owner.
/// </remarks>
public sealed class HeldInputTracker
{
    private readonly object _gate = new();

    // Press order; a handful of entries at most, so a list beats a map.
    private readonly List<Held> _held = [];

    /// <summary>
    /// Decide where <paramref name="evt"/> goes and update the record. A
    /// press goes to <paramref name="currentOwner"/> and is recorded (a
    /// repeat of a held key keeps its first destination); a release of a
    /// recorded press goes where the press went and is forgotten; anything
    /// else goes to <paramref name="currentOwner"/>.
    /// </summary>
    public MachineId Route(InputEvent evt, MachineId currentOwner)
    {
        ArgumentNullException.ThrowIfNull(evt);
        HeldIdentity id;
        bool isDown;
        switch (evt)
        {
            case KeyEvent k:
                id = HeldIdentity.Of(k);
                isDown = k.State == KeyState.Down;
                break;
            case MouseButtonEvent b:
                id = HeldIdentity.Of(b);
                isDown = b.State == ButtonState.Down;
                break;
            default:
                return currentOwner;
        }

        lock (_gate)
        {
            var index = _held.FindIndex(h => h.Identity == id);
            if (isDown)
            {
                if (index >= 0)
                {
                    return _held[index].Destination;
                }

                _held.Add(new Held(id, evt, currentOwner));
                return currentOwner;
            }

            if (index < 0)
            {
                return currentOwner;
            }

            var destination = _held[index].Destination;
            _held.RemoveAt(index);
            return destination;
        }
    }

    /// <summary>
    /// Whether a mouse button pressed toward <paramref name="destination"/>
    /// has not been released yet (a drag is in progress there). A release
    /// the hook never saw keeps this true until that button is pressed and
    /// released again.
    /// </summary>
    public bool HoldsButton(MachineId destination)
    {
        lock (_gate)
        {
            return _held.Exists(h => h.Press is MouseButtonEvent && h.Destination == destination);
        }
    }

    /// <summary>
    /// Forget every recorded mouse button; keys stay. For when the mouse hook
    /// goes (#81): a press left here would block edge pushes (#37) after its
    /// release went unseen.
    /// </summary>
    public void ForgetButtons()
    {
        lock (_gate)
        {
            _held.RemoveAll(h => h.Press is MouseButtonEvent);
        }
    }

    /// <summary>
    /// Forget every press sent to <paramref name="destination"/> and return
    /// the matching releases, newest press first (Alt is released before
    /// the Ctrl pressed ahead of it). Each release keeps the press's key or
    /// button and is addressed to <paramref name="destination"/>.
    /// </summary>
    public IReadOnlyList<InputEvent> TakeReleases(MachineId destination, long timestampUnixNs) =>
        Take(d => d == destination, timestampUnixNs);

    /// <summary>
    /// Forget every recorded press, wherever it went, and return the
    /// matching releases, newest press first, each addressed to the
    /// machine that saw its press. For when the presses can no longer be
    /// trusted to see their releases (the input desktop or session
    /// changed under the hook).
    /// </summary>
    public IReadOnlyList<InputEvent> TakeAllReleases(long timestampUnixNs) =>
        Take(_ => true, timestampUnixNs);

    private List<InputEvent> Take(Func<MachineId, bool> matches, long timestampUnixNs)
    {
        var releases = new List<InputEvent>();
        lock (_gate)
        {
            for (var i = _held.Count - 1; i >= 0; i--)
            {
                var held = _held[i];
                if (!matches(held.Destination))
                {
                    continue;
                }

                _held.RemoveAt(i);
                releases.Add(held.Press switch
                {
                    KeyEvent k => k with
                    {
                        Target = held.Destination,
                        TimestampUnixNs = timestampUnixNs,
                        Sequence = 0,
                        State = KeyState.Up,
                    },
                    MouseButtonEvent b => b with
                    {
                        Target = held.Destination,
                        TimestampUnixNs = timestampUnixNs,
                        Sequence = 0,
                        State = ButtonState.Up,
                    },
                    _ => throw new InvalidOperationException("Only keys and buttons are tracked."),
                });
            }
        }

        return releases;
    }

    private sealed record Held(HeldIdentity Identity, InputEvent Press, MachineId Destination);

    /// <summary>
    /// What makes two events the same physical key or button. Keys match
    /// on scan code + extended flag (stable across NumLock and layout
    /// changes that alter the virtual key); a key with no scan code falls
    /// back to its virtual key.
    /// </summary>
    private readonly record struct HeldIdentity(int Kind, int Code, bool Extended)
    {
        public static HeldIdentity Of(KeyEvent k) => k.ScanCode != 0
            ? new HeldIdentity(0, k.ScanCode, k.Extended)
            : new HeldIdentity(1, k.VirtualKey, k.Extended);

        public static HeldIdentity Of(MouseButtonEvent b) => new(2, (int)b.Button, false);
    }
}
