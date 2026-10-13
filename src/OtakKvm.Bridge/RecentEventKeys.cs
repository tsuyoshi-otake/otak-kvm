using OtakKvm.Core;

namespace OtakKvm.Bridge;

/// <summary>
/// The (<see cref="InputEvent.Origin"/>, <see cref="InputEvent.Sequence"/>)
/// keys of the events one machine's sessions delivered in the last
/// <c>window</c>, so the copy of an event that arrives on its second session
/// is recognised (#46). MWB writes every packet, with one Id, to both of its
/// connections to a machine; the Legacy transport's timestamp is the time of
/// receipt, so the router's loop guard does not see the second copy.
/// </summary>
/// <remarks>
/// The window bounds how long a key counts: the two copies arrive within
/// milliseconds of each other, while an Id can come back later: MWB saves
/// its packet counter only when it closes its sockets, so after a crash it
/// counts again from the saved value. At most <c>capacity</c> keys are kept. Not
/// thread-safe; the bridge calls it under its membership lock.
/// </remarks>
internal sealed class RecentEventKeys
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(5);
    public const int DefaultCapacity = 4096;

    private readonly HashSet<(MachineId Origin, long Sequence)> _keys = [];
    private readonly Queue<((MachineId Origin, long Sequence) Key, long RecordedAt)> _order = new();
    private readonly TimeSpan _window;
    private readonly int _capacity;
    private readonly TimeProvider _time;

    public RecentEventKeys(TimeProvider time, TimeSpan? window = null, int capacity = DefaultCapacity)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _time = time;
        _window = window ?? DefaultWindow;
        _capacity = capacity;
    }

    /// <summary>
    /// Records the key of <paramref name="evt"/>. False when the same key was
    /// recorded within the window. An event without a sequence (0) has no
    /// key: always true, nothing recorded.
    /// </summary>
    public bool Record(InputEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (evt.Sequence == 0)
        {
            return true;
        }

        var now = _time.GetTimestamp();
        while (_order.Count > 0
            && (_order.Count >= _capacity || _time.GetElapsedTime(_order.Peek().RecordedAt, now) > _window))
        {
            _keys.Remove(_order.Dequeue().Key);
        }

        var key = (evt.Origin, evt.Sequence);
        if (!_keys.Add(key))
        {
            return false;
        }

        _order.Enqueue((key, now));
        return true;
    }
}
