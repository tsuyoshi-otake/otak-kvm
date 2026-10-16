using System.Diagnostics;
using System.Runtime.InteropServices;
using OtakKvm.Input.Hooks;
using OtakKvm.Input.Interop;

namespace OtakKvm.Input.Tests;

/// <summary>
/// The hook pump thread (#36): a failed or hung hook install ends
/// <see cref="HookMessageThread.Start"/> with an error within its deadline,
/// and <see cref="HookMessageThread.InvokeAsync"/> runs work on the pump
/// thread, where hooks have to be installed again.
/// </summary>
public sealed class HookMessageThreadTests
{
    [Fact]
    public void Start_RethrowsWhatTheInstallThrew()
    {
        using var pump = new HookMessageThread();
        var watch = Stopwatch.StartNew();

        var ex = Should.Throw<InvalidOperationException>(
            () => pump.Start(_ => throw new InvalidOperationException("SetWindowsHookExW failed"), TimeSpan.FromSeconds(5)));

        ex.Message.ShouldBe("SetWindowsHookExW failed");
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public void Start_TimesOut_WhenTheInstallDoesNotFinish()
    {
        using var release = new ManualResetEventSlim();
        using var pump = new HookMessageThread();
        var watch = Stopwatch.StartNew();
        try
        {
            Should.Throw<TimeoutException>(() => pump.Start(_ => release.Wait(), TimeSpan.FromMilliseconds(200)));
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3));
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void Start_ReturnsOnceTheInstallHasRun_OnThePumpThread()
    {
        using var pump = new HookMessageThread();
        uint installedOn = 0;

        pump.Start(_ => installedOn = NativeMethods.GetCurrentThreadId());

        installedOn.ShouldNotBe(0u);
        installedOn.ShouldBe(pump.ThreadId);
    }

    [Fact]
    public async Task InvokeAsync_RunsOnThePumpThread()
    {
        using var pump = new HookMessageThread();
        pump.Start(_ => { });
        uint ranOn = 0;

        await pump.InvokeAsync(() => ranOn = NativeMethods.GetCurrentThreadId())
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        ranOn.ShouldBe(pump.ThreadId);
    }

    [Fact]
    public async Task InvokeAsync_FaultsWithTheActionsException_AndThePumpKeepsRunning()
    {
        using var pump = new HookMessageThread();
        pump.Start(_ => { });
        var ct = TestContext.Current.CancellationToken;

        var failed = pump.InvokeAsync(() => throw new InvalidOperationException("reinstall failed"));
        var ex = await Should.ThrowAsync<InvalidOperationException>(failed.WaitAsync(TimeSpan.FromSeconds(5), ct));
        ex.Message.ShouldBe("reinstall failed");

        var ran = false;
        await pump.InvokeAsync(() => ran = true).WaitAsync(TimeSpan.FromSeconds(5), ct);
        ran.ShouldBeTrue();
    }

    [Fact]
    public async Task InvokeAsync_RunsQueuedWorkInOrder()
    {
        using var pump = new HookMessageThread();
        pump.Start(_ => { });
        var order = new List<int>();

        var tasks = Enumerable.Range(0, 20).Select(i => pump.InvokeAsync(() => order.Add(i))).ToArray();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        order.ShouldBe(Enumerable.Range(0, 20));
    }

    [Fact]
    public async Task InvokeAsync_Faults_WhenThePumpIsNotRunning()
    {
        var notStarted = new HookMessageThread();
        await Should.ThrowAsync<ObjectDisposedException>(notStarted.InvokeAsync(() => { }));
        notStarted.Dispose();

        var disposed = new HookMessageThread();
        disposed.Start(_ => { });
        disposed.Dispose();
        var ran = false;
        await Should.ThrowAsync<ObjectDisposedException>(disposed.InvokeAsync(() => ran = true));
        ran.ShouldBeFalse();

        using var failed = new HookMessageThread();
        Should.Throw<InvalidOperationException>(() => failed.Start(_ => throw new InvalidOperationException()));
        await Should.ThrowAsync<ObjectDisposedException>(failed.InvokeAsync(() => { }));
    }

    [Fact]
    public async Task InvokeAsync_DoesNotComplete_WhileThePumpIsStuck()
    {
        // The watchdog bounds its wait on this: a stuck hook thread must not
        // look like a finished reinstall.
        using var release = new ManualResetEventSlim();
        using var pump = new HookMessageThread();
        pump.Start(_ => { });
        var ct = TestContext.Current.CancellationToken;
        var stuck = pump.InvokeAsync(() => release.Wait());
        var queued = pump.InvokeAsync(() => { });

        await Task.Delay(200, ct);
        stuck.IsCompleted.ShouldBeFalse();
        queued.IsCompleted.ShouldBeFalse();

        release.Set();
        await Task.WhenAll(stuck, queued).WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public async Task RespondsAsync_IsTrue_WhileThePumpRuns()
    {
        using var pump = new HookMessageThread();
        pump.Start(_ => { });

        (await pump.RespondsAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
    }

    [Fact]
    public async Task RespondsAsync_IsFalseWithinItsTimeout_WhileThePumpIsStuck()
    {
        // The agent's liveness answer (#15): a hook thread stuck in a
        // callback reads as not responding, without holding up the answer.
        using var release = new ManualResetEventSlim();
        using var pump = new HookMessageThread();
        pump.Start(_ => { });
        var stuck = pump.InvokeAsync(() => release.Wait());
        try
        {
            (await pump.RespondsAsync(TimeSpan.FromMilliseconds(200))
                .WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).ShouldBeFalse();
        }
        finally
        {
            release.Set();
        }

        await stuck.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        (await pump.RespondsAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
    }

    [Fact]
    public async Task RespondsAsync_IsFalse_WhenThePumpIsNotRunning()
    {
        using var notStarted = new HookMessageThread();
        (await notStarted.RespondsAsync(TimeSpan.FromSeconds(5))).ShouldBeFalse();

        var disposed = new HookMessageThread();
        disposed.Start(_ => { });
        disposed.Dispose();
        (await disposed.RespondsAsync(TimeSpan.FromSeconds(5))).ShouldBeFalse();
    }

    [Fact]
    public void ThePumpThread_RunsAtHighestPriority()
    {
        // At Normal, a program that kept every CPU busy made a mouse callback
        // wait 4 s for a time slice and Windows skipped the hook (#64).
        using var pump = new HookMessageThread();
        var managed = ThreadPriority.Normal;
        var native = 0;

        pump.Start(_ =>
        {
            managed = Thread.CurrentThread.Priority;
            native = GetThreadPriority(GetCurrentThread());
        });

        managed.ShouldBe(ThreadPriority.Highest);
        native.ShouldBe(ThreadPriorityHighest);
    }

    private const int ThreadPriorityHighest = 2;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern int GetThreadPriority(IntPtr thread);
}
