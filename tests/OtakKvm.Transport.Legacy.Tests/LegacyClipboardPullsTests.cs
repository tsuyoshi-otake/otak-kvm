using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Clipboard;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>One pull per announcement, one at a time per machine, the newest one wins (#75).</summary>
public sealed class LegacyClipboardPullsTests
{
    private static readonly MachineId A = new(0xA);
    private static readonly MachineId B = new(0xB);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    /// <summary>A pull that runs until it is told to end or cancelled.</summary>
    private sealed class Pull
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task.WaitAsync(Deadline);

        /// <summary>True when it was cancelled.</summary>
        public Task<bool> Ended => _ended.Task.WaitAsync(Deadline);

        public bool HasStarted => _started.Task.IsCompleted;

        public void End() => _end.TrySetResult();

        public async Task RunAsync(CancellationToken superseded)
        {
            _started.TrySetResult();
            await _end.Task.WaitAsync(superseded).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _ended.TrySetResult(superseded.IsCancellationRequested);
        }
    }

    [Fact]
    public async Task SameAnnouncement_IsPulledOnce_DuringAndAfterThePull()
    {
        var pulls = new LegacyClipboardPulls();
        var first = new Pull();
        var copy = new Pull();
        var lateCopy = new Pull();
        var next = new Pull();

        pulls.Announced(A, 1, first.RunAsync);
        pulls.Announced(A, 1, copy.RunAsync);
        await first.Started;
        first.End();
        (await first.Ended).ShouldBeFalse();
        pulls.Announced(A, 1, lateCopy.RunAsync);
        pulls.Announced(A, 2, next.RunAsync);

        await next.Started;
        copy.HasStarted.ShouldBeFalse();
        lateCopy.HasStarted.ShouldBeFalse();
        next.End();
    }

    [Fact]
    public async Task NewerAnnouncements_CancelTheRunningPull_AndOnlyTheNewestRunsNext()
    {
        var pulls = new LegacyClipboardPulls();
        var running = new Pull();
        var skipped = new Pull();
        var newest = new Pull();
        var other = new Pull();
        pulls.Announced(A, 1, running.RunAsync);
        await running.Started;

        // Holds the first pull's slot until both are queued.
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pulls.Announced(B, 1, async ct =>
        {
            await blocked.Task;
            await other.RunAsync(ct);
        });
        pulls.Announced(B, 2, skipped.RunAsync);
        pulls.Announced(B, 3, newest.RunAsync);
        blocked.SetResult();

        (await other.Ended).ShouldBeTrue();
        await newest.Started;
        skipped.HasStarted.ShouldBeFalse();
        newest.End();

        // Another machine's pull is not touched.
        running.End();
        (await running.Ended).ShouldBeFalse();
    }

    [Fact]
    public async Task ContentThatArrivesOtherwise_CancelsTheRunningPull_AndTheNextAnnouncementIsPulled()
    {
        var pulls = new LegacyClipboardPulls();
        var stale = new Pull();
        var next = new Pull();
        pulls.ContentArrived(A);
        pulls.Announced(A, 1, stale.RunAsync);
        await stale.Started;

        pulls.ContentArrived(A);

        (await stale.Ended).ShouldBeTrue();
        pulls.Announced(A, 2, next.RunAsync);
        await next.Started;
        next.End();
    }

    [Fact]
    public async Task PullThatThrows_DoesNotStopLaterOnes()
    {
        var pulls = new LegacyClipboardPulls();
        var next = new Pull();
        pulls.Announced(A, 1, _ => throw new InvalidOperationException());

        pulls.Announced(A, 2, next.RunAsync);

        await next.Started;
        next.End();
    }
}
