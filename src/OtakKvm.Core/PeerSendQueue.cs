namespace OtakKvm.Core;

/// <summary>What <see cref="PeerSendQueue.Enqueue"/> did with an event.</summary>
public enum SendQueueResult
{
    /// <summary>Added at the end.</summary>
    Queued,

    /// <summary>Merged into the mouse move queued right before it (the queue is full).</summary>
    Merged,

    /// <summary>Like <see cref="Merged"/>, and the first merge since the queue last drained to half its capacity.</summary>
    OverflowStarted,

    /// <summary>Rejected: the queue was completed.</summary>
    Closed,
}

/// <summary>
/// The outgoing events of one peer session, in order, for a single reader
/// (the transport's write pump); any thread may enqueue. Both transports
/// queue here, so <see cref="IPeer.SendAsync"/> never waits for the network.
/// Only mouse moves are bounded: once <c>capacity</c> events are waiting, a
/// move merges into a move queued right before it (an absolute move
/// replaces it, relative deltas add up) instead of adding an entry, so
/// pointer motion never grows a backed-up queue and the cursor still ends
/// where it should. Keys, buttons, wheel, clipboard text and every other
/// event are always queued, since losing one leaves a key or button stuck; a
/// connection that stays blocked has to be ended by its transport instead.
/// A clipboard image still waiting is dropped when newer clipboard content
/// for the same target is queued: only the last content counts, and images
/// of several MiB would otherwise pile up behind a slow connection.
/// </summary>
public sealed class PeerSendQueue
{
    private readonly Lock _gate = new();
    private readonly LinkedList<InputEvent> _items = new();
    private readonly SemaphoreSlim _available = new(0);
    private readonly int _capacity;
    private bool _completed;
    private bool _overflowing;

    public PeerSendQueue(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    public SendQueueResult Enqueue(InputEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        lock (_gate)
        {
            if (_completed)
            {
                return SendQueueResult.Closed;
            }

            if (_items.Count >= _capacity && _items.Last is { } last && TryMerge(last.Value, evt) is { } merged)
            {
                last.Value = merged;
                if (_overflowing)
                {
                    return SendQueueResult.Merged;
                }

                _overflowing = true;
                return SendQueueResult.OverflowStarted;
            }

            if (evt is ClipboardTextEvent or ClipboardImageEvent)
            {
                RemoveWaitingImages(evt.Target);
            }

            _items.AddLast(evt);
            _available.Release();
            return SendQueueResult.Queued;
        }
    }

    /// <summary>The next event, or <c>null</c> once the queue is completed and drained.</summary>
    public async ValueTask<InputEvent?> DequeueAsync(CancellationToken ct)
    {
        while (true)
        {
            await _available.WaitAsync(ct).ConfigureAwait(false);
            lock (_gate)
            {
                if (_items.First is { } first)
                {
                    _items.RemoveFirst();
                    if (_items.Count <= _capacity / 2)
                    {
                        _overflowing = false;
                    }

                    return first.Value;
                }

                if (_completed)
                {
                    // Leave the signal set so every later call ends too.
                    _available.Release();
                    return null;
                }
            }
        }
    }

    /// <summary>No more events are accepted; the reader still gets the ones already queued.</summary>
    public void Complete()
    {
        lock (_gate)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            _available.Release();
        }
    }

    // Under _gate. The signal of a removed entry stays set; DequeueAsync
    // finds nothing for it and waits again.
    private void RemoveWaitingImages(MachineId target)
    {
        for (var node = _items.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value is ClipboardImageEvent && node.Value.Target == target)
            {
                _items.Remove(node);
            }

            node = next;
        }
    }

    /// <summary>
    /// The single move that has the effect of <paramref name="queued"/>
    /// followed by <paramref name="next"/>, or <c>null</c> when they cannot
    /// be merged (not both moves of the same kind between the same machines).
    /// </summary>
    internal static InputEvent? TryMerge(InputEvent queued, InputEvent next)
    {
        if (queued is not MouseMoveEvent q
            || next is not MouseMoveEvent n
            || q.Absolute != n.Absolute
            || q.Origin != n.Origin
            || q.Target != n.Target)
        {
            return null;
        }

        return n.Absolute ? n : n with { DeltaX = q.DeltaX + n.DeltaX, DeltaY = q.DeltaY + n.DeltaY };
    }
}
