using OtakKvm.TestSupport;

namespace OtakKvm.Core.Tests;

/// <summary>
/// The bounded outgoing queue of a peer session (#2, #20): only mouse
/// moves merge once it is full; keys and buttons are never dropped.
/// </summary>
public class PeerSendQueueTests
{
    private static readonly MachineId Self = new(0xAAAA1111u);
    private static readonly MachineId PeerB = new(0xBBBB2222u);
    private static readonly MachineId PeerC = new(0xCCCC3333u);

    private static MouseMoveEvent Move(int dx, int dy, bool absolute = false, MachineId? target = null) => new()
    {
        Origin = Self,
        Target = target ?? PeerB,
        TimestampUnixNs = 0,
        DeltaX = dx,
        DeltaY = dy,
        Absolute = absolute,
    };

    private static KeyEvent Key(ushort vk, KeyState state = KeyState.Down) => new()
    {
        Origin = Self,
        Target = PeerB,
        TimestampUnixNs = 0,
        VirtualKey = vk,
        ScanCode = 0,
        State = state,
    };

    private static MouseButtonEvent Button(ButtonState state) => new()
    {
        Origin = Self,
        Target = PeerB,
        TimestampUnixNs = 0,
        Button = MouseButton.Left,
        State = state,
    };

    private static async Task<List<InputEvent>> DrainAsync(PeerSendQueue queue)
    {
        queue.Complete();
        var items = new List<InputEvent>();
        while (await queue.DequeueAsync(CancellationToken.None) is { } evt)
        {
            items.Add(evt);
        }

        return items;
    }

    [Fact]
    public async Task BelowCapacity_EverythingIsQueuedInOrder()
    {
        var queue = new PeerSendQueue(4);
        InputEvent[] sent = [Move(1, 1), Move(2, 2), Key(65), Move(3, 3)];

        foreach (var evt in sent)
        {
            queue.Enqueue(evt).ShouldBe(SendQueueResult.Queued);
        }

        (await DrainAsync(queue)).ShouldBe(sent);
    }

    [Fact]
    public async Task Full_RelativeMovesAddUpIntoTheLastOne()
    {
        var queue = new PeerSendQueue(2);
        queue.Enqueue(Key(65));
        queue.Enqueue(Move(1, 2));

        queue.Enqueue(Move(10, 20)).ShouldBe(SendQueueResult.OverflowStarted);
        queue.Enqueue(Move(-3, 4)).ShouldBe(SendQueueResult.Merged);
        queue.Count.ShouldBe(2);

        var items = await DrainAsync(queue);
        items.Count.ShouldBe(2);
        var merged = items[1].ShouldBeOfType<MouseMoveEvent>();
        merged.DeltaX.ShouldBe(8);
        merged.DeltaY.ShouldBe(26);
        merged.Absolute.ShouldBeFalse();
    }

    [Fact]
    public async Task Full_AnAbsoluteMoveReplacesTheLastOne()
    {
        var queue = new PeerSendQueue(1);
        queue.Enqueue(Move(100, 100, absolute: true));

        var latest = Move(5000, 6000, absolute: true);
        queue.Enqueue(latest).ShouldBe(SendQueueResult.OverflowStarted);

        (await DrainAsync(queue)).ShouldBe([latest]);
    }

    [Fact]
    public async Task Full_KeysAndButtonsAreAlwaysQueued()
    {
        var queue = new PeerSendQueue(2);
        queue.Enqueue(Move(1, 1));
        queue.Enqueue(Move(1, 1));

        InputEvent[] mustArrive = [Button(ButtonState.Down), Key(65), Key(65, KeyState.Up), Button(ButtonState.Up)];
        foreach (var evt in mustArrive)
        {
            queue.Enqueue(evt).ShouldBe(SendQueueResult.Queued);
        }

        var items = await DrainAsync(queue);
        items.Count.ShouldBe(6);
        items.Skip(2).ShouldBe(mustArrive);
    }

    [Fact]
    public async Task Full_AMoveAfterAKey_IsQueuedSoItStaysAfterTheKey()
    {
        var queue = new PeerSendQueue(2);
        queue.Enqueue(Move(1, 1));
        queue.Enqueue(Key(65));

        queue.Enqueue(Move(7, 7)).ShouldBe(SendQueueResult.Queued);
        queue.Enqueue(Move(1, 1)).ShouldBe(SendQueueResult.OverflowStarted);

        var items = await DrainAsync(queue);
        items.Count.ShouldBe(3);
        items[1].ShouldBeOfType<KeyEvent>();
        items[2].ShouldBeOfType<MouseMoveEvent>().DeltaX.ShouldBe(8);
    }

    [Fact]
    public void MovesOfADifferentKindOrToAnotherMachine_DoNotMerge()
    {
        PeerSendQueue.TryMerge(Move(1, 1), Move(1, 1, absolute: true)).ShouldBeNull();
        PeerSendQueue.TryMerge(Move(1, 1, absolute: true), Move(1, 1)).ShouldBeNull();
        PeerSendQueue.TryMerge(Move(1, 1), Move(1, 1, target: PeerC)).ShouldBeNull();
        PeerSendQueue.TryMerge(Move(1, 1), Move(1, 1) with { Origin = PeerC }).ShouldBeNull();
        PeerSendQueue.TryMerge(Key(65), Move(1, 1)).ShouldBeNull();
        PeerSendQueue.TryMerge(Move(1, 1), Key(65)).ShouldBeNull();
    }

    [Fact]
    public void Merge_KeepsTheNewerEventsOtherFields()
    {
        var newer = Move(2, 3) with { Sequence = 42, TimestampUnixNs = 99 };

        var merged = PeerSendQueue.TryMerge(Move(1, 1), newer).ShouldBeOfType<MouseMoveEvent>();

        merged.Sequence.ShouldBe(42);
        merged.TimestampUnixNs.ShouldBe(99);
        merged.DeltaX.ShouldBe(3);
        merged.DeltaY.ShouldBe(4);
    }

    [Fact]
    public async Task OverflowStarted_IsReportedOncePerEpisode_AndAgainAfterDrainingToHalf()
    {
        var queue = new PeerSendQueue(4);
        for (var i = 0; i < 4; i++)
        {
            queue.Enqueue(Move(1, 1));
        }

        queue.Enqueue(Move(1, 1)).ShouldBe(SendQueueResult.OverflowStarted);
        queue.Enqueue(Move(1, 1)).ShouldBe(SendQueueResult.Merged);

        // 3 left is above half: same episode.
        await queue.DequeueAsync(CancellationToken.None);
        queue.Enqueue(Move(1, 1)).ShouldBe(SendQueueResult.Queued);
        queue.Enqueue(Move(1, 1)).ShouldBe(SendQueueResult.Merged);

        // 2 left is half: the episode ends.
        await queue.DequeueAsync(CancellationToken.None);
        await queue.DequeueAsync(CancellationToken.None);
        queue.Enqueue(Move(1, 1)).ShouldBe(SendQueueResult.Queued);
        queue.Enqueue(Move(1, 1)).ShouldBe(SendQueueResult.Queued);
        queue.Enqueue(Move(1, 1)).ShouldBe(SendQueueResult.OverflowStarted);
    }

    [Fact]
    public async Task Complete_RejectsNewEvents_AndTheReaderDrainsThenGetsNullEveryTime()
    {
        var queue = new PeerSendQueue(4);
        var key = Key(65);
        queue.Enqueue(key);

        queue.Complete();
        queue.Complete();

        queue.Enqueue(Key(66)).ShouldBe(SendQueueResult.Closed);
        (await queue.DequeueAsync(CancellationToken.None)).ShouldBe(key);
        (await queue.DequeueAsync(CancellationToken.None)).ShouldBeNull();
        (await queue.DequeueAsync(CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task Dequeue_WaitsForAnEvent()
    {
        var queue = new PeerSendQueue(4);

        var pending = queue.DequeueAsync(CancellationToken.None).AsTask();
        await Task.Delay(50);
        pending.IsCompleted.ShouldBeFalse();

        var key = Key(65);
        queue.Enqueue(key);
        (await pending.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(key);
    }

    [Fact]
    public async Task Dequeue_IsCancellable()
    {
        var queue = new PeerSendQueue(4);
        using var cts = new CancellationTokenSource();

        var pending = queue.DequeueAsync(cts.Token).AsTask();
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(pending);
    }

    [Fact]
    public void Capacity_MustBePositive()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new PeerSendQueue(0));
    }

    private static ClipboardImageEvent Image(byte seed, MachineId? target = null) =>
        PngSample.Event(Self, PngSample.OfLength(seed: seed)) with { Target = target ?? MachineId.None };

    private static ClipboardTextEvent Text(string text) => new()
    {
        Origin = Self,
        Target = MachineId.None,
        TimestampUnixNs = 0,
        Text = text,
    };

    // Images are MiB each: behind a slow link only the last copy may wait.
    [Fact]
    public async Task WaitingImage_IsDroppedForNewerClipboardContent_AndNothingElseMoves()
    {
        var queue = new PeerSendQueue(16);
        var newest = Image(3);
        InputEvent[] kept = [Key(65), Text("first"), Key(66), Key(67), newest];
        queue.Enqueue(kept[0]);
        queue.Enqueue(kept[1]);
        queue.Enqueue(Image(1));
        queue.Enqueue(kept[2]);
        queue.Enqueue(Image(2));
        queue.Enqueue(kept[3]);

        queue.Enqueue(newest).ShouldBe(SendQueueResult.Queued);

        queue.Count.ShouldBe(kept.Length);
        (await DrainAsync(queue)).ShouldBe(kept);
    }

    [Fact]
    public async Task WaitingImage_IsDroppedForNewerText_ButNotForAnotherTarget()
    {
        var queue = new PeerSendQueue(16);
        var elsewhere = Image(1, PeerC);
        var text = Text("newer");
        queue.Enqueue(elsewhere);
        queue.Enqueue(Image(2));

        queue.Enqueue(text);

        (await DrainAsync(queue)).ShouldBe([elsewhere, text]);
    }

    // The reader wakes once for the dropped image and must wait again.
    [Fact]
    public async Task ReaderWaitsForTheNextEvent_AfterADroppedImage()
    {
        var queue = new PeerSendQueue(16);
        queue.Enqueue(Image(1));
        queue.Enqueue(Text("newer"));
        (await queue.DequeueAsync(CancellationToken.None)).ShouldBeOfType<ClipboardTextEvent>();

        var next = queue.DequeueAsync(CancellationToken.None).AsTask();
        await Task.Delay(50);
        next.IsCompleted.ShouldBeFalse();
        queue.Enqueue(Key(65));

        (await next.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeOfType<KeyEvent>();
    }
}
