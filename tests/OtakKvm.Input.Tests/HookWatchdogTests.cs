using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.Hooks;

namespace OtakKvm.Input.Tests;

/// <summary>
/// The hook watchdog (#36): hooks that Windows removed are noticed from the
/// gap between the last input Windows saw and the hooks' last callback, and
/// reinstalled with backoff; callback faults and slow callbacks are reported
/// at a bounded rate, never with the exception message.
/// </summary>
public sealed class HookWatchdogTests
{
    [Fact]
    public async Task SilentHooks_AreReinstalled_WithOneWarning()
    {
        using var rig = new Rig();
        rig.InputAfterLastCallback(5000);

        await rig.CheckAsync();

        rig.Reinstalls.ShouldBe(1);
        var entry = rig.Log.WithId(KvmLogEvents.InputHookSilent.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<int>("SilentMs").ShouldBe(5000);
        entry.Prop<string>("Outcome").ShouldBe("Reinstalled");
        entry.Prop<int>("Reinstalls").ShouldBe(1);
        entry.Exception.ShouldBeNull();
    }

    [Fact]
    public async Task InputUpToTheThreshold_IsNotSilence()
    {
        using var rig = new Rig();
        rig.InputAfterLastCallback(HookWatchdog.SilenceThresholdMs);

        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(0);

        rig.InputAfterLastCallback(HookWatchdog.SilenceThresholdMs + 1);
        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(1);
    }

    [Fact]
    public async Task InputTheHooksSaw_IsNotSilence()
    {
        using var rig = new Rig();
        rig.InputAfterLastCallback(60_000);
        rig.HookCallback();                 // the hooks saw it after all
        rig.InputAfterLastCallback(0);

        await rig.CheckAsync();

        rig.Reinstalls.ShouldBe(0);
        rig.Log.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task NoAnswerFromWindows_DoesNothing()
    {
        using var rig = new Rig();
        rig.LastInput = null;

        await rig.CheckAsync();

        rig.Reinstalls.ShouldBe(0);
        rig.DesktopChecks.ShouldBe(0);
        rig.Log.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task InputOnAnotherDesktop_IsSetAside()
    {
        // UAC prompt, Ctrl+Alt+Del screen, lock screen: the hooks cannot see
        // that input, so it is not silence, not even after returning.
        using var rig = new Rig();
        rig.OurDesktop = false;
        rig.InputAfterLastCallback(5000);

        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(0);
        rig.DesktopChecks.ShouldBe(1);

        rig.OurDesktop = true;
        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(0);

        // Newer input on our desktop that the hooks missed still counts.
        rig.InputAfterLastCallback(5000 + HookWatchdog.SilenceThresholdMs + 1);
        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(1);
        rig.Log.WithId(KvmLogEvents.InputHookSilent.Id).ShouldHaveSingleItem()
            .Prop<int>("SilentMs").ShouldBe(HookWatchdog.SilenceThresholdMs + 1);
    }

    [Fact]
    public async Task Reinstalls_BackOff_Doubling_UpToTheCap_AndOnlyTheFirstWarns()
    {
        using var rig = new Rig();
        rig.InputAfterLastCallback(60_000);
        rig.ReinstallKeepsTheSilence = true;

        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(1);

        var expected = new[] { 10, 20, 40, 80, 160, 300, 300 };
        for (var i = 0; i < expected.Length; i++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(expected[i]) - TimeSpan.FromMilliseconds(1));
            await rig.CheckAsync();
            rig.Reinstalls.ShouldBe(i + 1, $"attempt {i + 2} came before its {expected[i]} s backoff");

            rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
            await rig.CheckAsync();
            rig.Reinstalls.ShouldBe(i + 2, $"attempt {i + 2} did not come after its {expected[i]} s backoff");
        }

        var silent = rig.Log.WithId(KvmLogEvents.InputHookSilent.Id);
        silent.Count.ShouldBe(expected.Length + 1);
        silent[0].Level.ShouldBe(LogLevel.Warning);
        silent.Skip(1).ShouldAllBe(e => e.Level == LogLevel.Debug);
        silent.Select(e => e.Prop<int>("Reinstalls")).ShouldBe(Enumerable.Range(1, expected.Length + 1));
    }

    [Fact]
    public async Task HooksThatSeeInputAgain_EndTheOutage()
    {
        using var rig = new Rig();
        rig.InputAfterLastCallback(5000);
        rig.ReinstallKeepsTheSilence = true;
        await rig.CheckAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(2);

        rig.Clock.Advance(TimeSpan.FromMilliseconds(1500));
        rig.HookCallback();
        await rig.CheckAsync();

        var resumed = rig.Log.WithId(KvmLogEvents.InputHookResumed.Id).ShouldHaveSingleItem();
        resumed.Level.ShouldBe(LogLevel.Information);
        resumed.Prop<int>("Reinstalls").ShouldBe(2);
        resumed.Prop<long>("SinceReinstallMs").ShouldBe(1500);

        // A later outage starts over: no backoff carried over, a new warning.
        rig.InputAfterLastCallback(5000);
        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(3);
        var last = rig.Log.WithId(KvmLogEvents.InputHookSilent.Id)[^1];
        last.Level.ShouldBe(LogLevel.Warning);
        last.Prop<int>("Reinstalls").ShouldBe(1);
    }

    [Fact]
    public async Task NoCallbackSinceTheReinstall_DoesNotEndTheOutage()
    {
        using var rig = new Rig();
        rig.InputAfterLastCallback(5000);
        await rig.CheckAsync();

        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        await rig.CheckAsync();

        rig.Log.WithId(KvmLogEvents.InputHookResumed.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task WithTheMouseHookOff_MissedInputIsNoOutage_AndTheKeyboardHookIsRefreshedEveryFiveMinutes()
    {
        // #81: mouse input that nobody should have seen still moves Windows' last input.
        using var rig = new Rig();
        rig.MouseCaptureOn = false;
        rig.ReinstallKeepsTheSilence = true;
        rig.InputAfterLastCallback(60_000);

        await rig.CheckAsync();
        rig.Clock.Advance(HookWatchdog.MaxBackoff - TimeSpan.FromMilliseconds(1));
        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(0);

        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await rig.CheckAsync();
        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(1);

        rig.Clock.Advance(HookWatchdog.MaxBackoff);
        rig.HookCallback();             // a key: the keyboard hook works
        rig.InputAfterLastCallback(0);
        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(1);
        rig.Log.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task WithTheMouseHookOnAgain_SilenceIsAnOutageAtOnce()
    {
        using var rig = new Rig();
        rig.MouseCaptureOn = false;
        rig.InputAfterLastCallback(60_000);
        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(0);

        rig.MouseCaptureOn = true;
        rig.InputAfterLastCallback(5000);
        await rig.CheckAsync();

        rig.Reinstalls.ShouldBe(1);
        rig.Log.WithId(KvmLogEvents.InputHookSilent.Id).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task WithTheMouseHookOff_AFailedRefreshIsLogged_WithoutAnOutage()
    {
        using var rig = new Rig();
        rig.MouseCaptureOn = false;
        rig.InputAfterLastCallback(60_000);
        rig.OnReinstall = () => Task.FromException(new Win32Exception(5));
        await rig.CheckAsync();
        rig.Clock.Advance(HookWatchdog.MaxBackoff);
        await rig.CheckAsync();

        var entry = rig.Log.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Outcome").ShouldBe("Failed");
        rig.Log.WithId(KvmLogEvents.InputHookSilent.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailedReinstall_IsLoggedWithItsException()
    {
        using var rig = new Rig();
        rig.InputAfterLastCallback(5000);
        var error = new Win32Exception(5);
        rig.OnReinstall = () => Task.FromException(error);

        await rig.CheckAsync();

        var entry = rig.Log.WithId(KvmLogEvents.InputHookSilent.Id).ShouldHaveSingleItem();
        entry.Prop<string>("Outcome").ShouldBe("Failed");
        entry.Exception.ShouldBeSameAs(error);

        // It is retried after the backoff.
        rig.OnReinstall = null;
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        await rig.CheckAsync();
        rig.Log.WithId(KvmLogEvents.InputHookSilent.Id)[^1].Prop<string>("Outcome").ShouldBe("Reinstalled");
    }

    [Fact]
    public async Task AReinstallThatThrowsAtOnce_IsAFailure()
    {
        using var rig = new Rig();
        rig.InputAfterLastCallback(5000);
        rig.OnReinstall = () => throw new ObjectDisposedException("pump");

        await rig.CheckAsync();

        var entry = rig.Log.WithId(KvmLogEvents.InputHookSilent.Id).ShouldHaveSingleItem();
        entry.Prop<string>("Outcome").ShouldBe("Failed");
        entry.Exception.ShouldBeOfType<ObjectDisposedException>();
    }

    [Fact]
    public async Task AStuckHookThread_IsPumpUnresponsive_AndGetsNoSecondReinstallQueued()
    {
        using var rig = new Rig(reinstallTimeout: TimeSpan.FromMilliseconds(50));
        rig.InputAfterLastCallback(5000);
        var stuck = new TaskCompletionSource();
        rig.OnReinstall = () => stuck.Task;

        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(1);
        rig.Log.WithId(KvmLogEvents.InputHookSilent.Id)[^1].Prop<string>("Outcome").ShouldBe("PumpUnresponsive");

        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(1);         // not queued again
        var second = rig.Log.WithId(KvmLogEvents.InputHookSilent.Id)[^1];
        second.Prop<string>("Outcome").ShouldBe("PumpUnresponsive");
        second.Prop<int>("Reinstalls").ShouldBe(2);

        stuck.SetResult();
        rig.OnReinstall = null;
        rig.Clock.Advance(TimeSpan.FromSeconds(20));
        await rig.CheckAsync();
        rig.Reinstalls.ShouldBe(2);
        rig.Log.WithId(KvmLogEvents.InputHookSilent.Id)[^1].Prop<string>("Outcome").ShouldBe("Reinstalled");
    }

    [Fact]
    public async Task Faults_AreReportedAtOnce_ThenAtMostOncePerInterval_WithoutTheMessage()
    {
        using var rig = new Rig();
        for (var i = 0; i < 3; i++)
        {
            rig.Health.Fault(HookKind.Mouse, Thrown(new ArgumentOutOfRangeException("vk", "key 0x41 was not mapped")));
        }

        await rig.CheckAsync();

        var first = rig.Log.WithId(KvmLogEvents.InputHookFault.Id).ShouldHaveSingleItem();
        first.Level.ShouldBe(LogLevel.Error);
        first.Prop<HookKind>("Kind").ShouldBe(HookKind.Mouse);
        first.Prop<long>("Count").ShouldBe(3);
        first.Prop<string>("ExceptionType").ShouldBe(typeof(ArgumentOutOfRangeException).FullName);
        first.Prop<string>("StackTrace").ShouldNotBeNullOrEmpty();
        first.Exception.ShouldBeNull();
        first.Message.ShouldNotContain("0x41");

        // More faults within the interval wait and are counted together.
        rig.Health.Fault(HookKind.Mouse, Thrown(new InvalidOperationException()));
        rig.Health.Fault(HookKind.Mouse, Thrown(new InvalidOperationException()));
        rig.Clock.Advance(HookWatchdog.ReportInterval - TimeSpan.FromMilliseconds(1));
        await rig.CheckAsync();
        rig.Log.WithId(KvmLogEvents.InputHookFault.Id).Count.ShouldBe(1);

        // The other hook has its own interval.
        rig.Health.Fault(HookKind.Keyboard, Thrown(new InvalidOperationException()));
        await rig.CheckAsync();
        rig.Log.WithId(KvmLogEvents.InputHookFault.Id)[^1].Prop<HookKind>("Kind").ShouldBe(HookKind.Keyboard);

        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await rig.CheckAsync();
        var faults = rig.Log.WithId(KvmLogEvents.InputHookFault.Id);
        faults.Count.ShouldBe(3);
        faults[^1].Prop<HookKind>("Kind").ShouldBe(HookKind.Mouse);
        faults[^1].Prop<long>("Count").ShouldBe(2);
        faults[^1].Prop<string>("ExceptionType").ShouldBe(typeof(InvalidOperationException).FullName);
    }

    [Fact]
    public async Task SlowCallbacks_AreReportedWithTheLongest_AtMostOncePerInterval()
    {
        using var rig = new Rig();
        var now = Stopwatch.GetTimestamp();
        rig.Health.Exit(HookKind.Keyboard, now - Stopwatch.Frequency / 2);    // ~500 ms
        rig.Health.Exit(HookKind.Keyboard, now - Stopwatch.Frequency / 5);    // ~200 ms

        await rig.CheckAsync();

        var entry = rig.Log.WithId(KvmLogEvents.InputHookSlow.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<HookKind>("Kind").ShouldBe(HookKind.Keyboard);
        entry.Prop<long>("Count").ShouldBe(2);
        entry.Prop<long>("MaxMs").ShouldBeInRange(500, 600);
        entry.Prop<long>("ThresholdMs").ShouldBe(100);

        rig.Health.Exit(HookKind.Keyboard, Stopwatch.GetTimestamp() - Stopwatch.Frequency / 4);
        await rig.CheckAsync();
        rig.Log.WithId(KvmLogEvents.InputHookSlow.Id).Count.ShouldBe(1);

        rig.Clock.Advance(HookWatchdog.ReportInterval);
        await rig.CheckAsync();
        var later = rig.Log.WithId(KvmLogEvents.InputHookSlow.Id)[^1];
        later.Prop<long>("Count").ShouldBe(1);
        later.Prop<long>("MaxMs").ShouldBeInRange(250, 350);
    }

    [Fact]
    public async Task TheTimerLoop_ChecksOnItsOwn_AndStopsOnDispose()
    {
        // Asynchronous continuations: the test must not resume on the loop's thread.
        var reinstalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var health = new HookHealth();
        var log = new DiagnosticLogCapture<HookWatchdog>();
        var watchdog = new HookWatchdog(
            health,
            () =>
            {
                reinstalled.TrySetResult();
                return Task.CompletedTask;
            },
            () => unchecked(health.LastSeenTick + 10_000),
            () => true,
            log);

        watchdog.Start();
        await reinstalled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var watch = Stopwatch.StartNew();
        watchdog.Dispose();
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        Should.Throw<ObjectDisposedException>(watchdog.Start);
    }

    private static Exception Thrown(Exception ex)
    {
        try
        {
            throw ex;
        }
        catch (Exception caught)
        {
            return caught;
        }
    }

    private sealed class Rig : IDisposable
    {
        private readonly HookWatchdog _watchdog;

        public Rig(TimeSpan? reinstallTimeout = null)
        {
            _watchdog = new HookWatchdog(
                Health,
                () =>
                {
                    Reinstalls++;
                    if (OnReinstall is { } custom)
                    {
                        return custom();
                    }

                    if (!ReinstallKeepsTheSilence)
                    {
                        Health.MarkInstalled();
                    }

                    return Task.CompletedTask;
                },
                () => LastInput,
                () =>
                {
                    DesktopChecks++;
                    return OurDesktop;
                },
                Log,
                Clock,
                reinstallTimeout,
                () => MouseCaptureOn);
        }

        public HookHealth Health { get; } = new();

        public DiagnosticManualClock Clock { get; } = new();

        public DiagnosticLogCapture<HookWatchdog> Log { get; } = new();

        public uint? LastInput { get; set; }

        public bool OurDesktop { get; set; } = true;

        public bool MouseCaptureOn { get; set; } = true;

        public int DesktopChecks { get; private set; }

        public int Reinstalls { get; private set; }

        /// <summary>Replaces the reinstall (after counting it).</summary>
        public Func<Task>? OnReinstall { get; set; }

        /// <summary>The reinstall leaves the last-seen tick alone, as if Windows kept the hooks from working.</summary>
        public bool ReinstallKeepsTheSilence { get; set; }

        /// <summary>Windows saw input <paramref name="ms"/> after the hooks' last callback.</summary>
        public void InputAfterLastCallback(int ms) => LastInput = unchecked(Health.LastSeenTick + (uint)ms);

        public void HookCallback() => Health.Exit(HookKind.Mouse, Health.Enter());

        public Task CheckAsync() => _watchdog.CheckAsync(TestContext.Current.CancellationToken);

        public void Dispose() => _watchdog.Dispose();
    }
}
