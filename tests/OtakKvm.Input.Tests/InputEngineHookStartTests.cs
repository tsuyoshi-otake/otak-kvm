using System.Diagnostics;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.Hooks;

namespace OtakKvm.Input.Tests;

/// <summary>
/// Starting input capture (#36): a hook install that fails or hangs ends
/// <see cref="InputEngine.Start(MachineId)"/> with an error and a 3054 line
/// within the deadline, instead of hanging the agent or leaving it running
/// without capture; and the watchdog's reinstall puts working hooks back.
/// </summary>
public sealed class InputEngineHookStartTests
{
    private static readonly MachineId Self = new(0x11111111u);

    [Fact]
    public void Start_Throws_AndLogs3054_WhenTheHooksFail_AndIsNotLeftHalfStarted()
    {
        var log = new DiagnosticLogCapture<InputEngine>();
        using var engine = new InputEngine(log);
        var attempts = 0;
        void Fail()
        {
            attempts++;
            throw new InvalidOperationException("SetWindowsHookExW(WH_MOUSE_LL) failed");
        }

        var watch = Stopwatch.StartNew();
        Should.Throw<InvalidOperationException>(() => engine.Start(Self, TimeSpan.FromSeconds(5), Fail));
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(4));

        var entry = log.WithId(KvmLogEvents.InputHooksStartFailed.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Critical);
        entry.Prop<long>("TimeoutMs").ShouldBe(5000);
        entry.Exception.ShouldBeOfType<InvalidOperationException>();
        log.Entries.ShouldNotContain(e => e.Message.StartsWith("Input engine started", StringComparison.Ordinal));

        // A second start tries again rather than returning as if started.
        Should.Throw<InvalidOperationException>(() => engine.Start(Self, TimeSpan.FromSeconds(5), Fail));
        attempts.ShouldBe(2);
        log.WithId(KvmLogEvents.InputHooksStartFailed.Id).Count.ShouldBe(2);
    }

    [Fact]
    public void Start_TimesOut_AndLogs3054_WhenTheHooksDoNotInstallInTime()
    {
        var log = new DiagnosticLogCapture<InputEngine>();
        using var release = new ManualResetEventSlim();
        using var engine = new InputEngine(log);
        var installReturned = false;
        try
        {
            // The install hangs until the test lets it go. The cap only turns
            // a Start that waits for it into a failure instead of a hung run.
            var timeout = Should.Throw<TimeoutException>(
                () => engine.Start(Self, TimeSpan.FromMilliseconds(300), () =>
                {
                    release.Wait(TimeSpan.FromSeconds(60));
                    Volatile.Write(ref installReturned, true);
                }));

            // Start gave up on the deadline it was given (not the 5 s
            // default) while the install still hung. No wall-clock bound:
            // Start also waits up to 2 s for the stuck hook thread, and a
            // loaded 2-core run overran 4 s (#58).
            timeout.Message.ShouldContain("within 300 ms");
            Volatile.Read(ref installReturned).ShouldBeFalse();
        }
        finally
        {
            release.Set();
        }

        var entry = log.WithId(KvmLogEvents.InputHooksStartFailed.Id).ShouldHaveSingleItem();
        entry.Prop<long>("TimeoutMs").ShouldBe(300);
        entry.Exception.ShouldBeOfType<TimeoutException>();
    }

    [Fact]
    public async Task ReinstallHooksAsync_PutsWorkingHooksBack()
    {
        // Started without hooks (as if Windows had removed them), the
        // watchdog's reinstall installs real ones that feed the health record.
        using var engine = new InputEngine();
        engine.Start(Self, TimeSpan.FromSeconds(5), installHooks: () => { });
        var ct = TestContext.Current.CancellationToken;
        var before = engine.HookHealth.LastSeenTick;
        await Task.Delay(30, ct);

        await engine.ReinstallHooksAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);

        unchecked((int)(engine.HookHealth.LastSeenTick - before)).ShouldBeGreaterThanOrEqualTo(20);

        // Reference hooks on their own thread tell "this desktop delivers no
        // injected input" (skip) apart from "a reinstalled hook is dead" (fail).
        var reference = new HookHealth();
        LowLevelMouseHook? referenceMouse = null;
        LowLevelKeyboardHook? referenceKeyboard = null;
        using var referencePump = new HookMessageThread();
        referencePump.Start(_ =>
        {
            referenceMouse = new LowLevelMouseHook(reference);
            referenceMouse.Install(_ => false);
            referenceKeyboard = new LowLevelKeyboardHook(reference);
            referenceKeyboard.Install(_ => false);
        });

        try
        {
            await ExpectTheEngineSees(HookCallbackTests.SendNudge, "mouse");
            await ExpectTheEngineSees(HookCallbackTests.SendUnassignedKey, "keyboard");
        }
        finally
        {
            await referencePump.InvokeAsync(() =>
            {
                referenceMouse?.Dispose();
                referenceKeyboard?.Dispose();
            }).WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
        }

        async Task ExpectTheEngineSees(Func<bool> inject, string hook)
        {
            var events = engine.HookHealth.Events;
            var referenceEvents = reference.Events;
            if (!inject())
            {
                Assert.Skip("SendInput was refused (no interactive desktop).");
            }

            var deadline = Stopwatch.StartNew();
            while ((engine.HookHealth.Events == events || reference.Events == referenceEvents)
                && deadline.Elapsed < TimeSpan.FromSeconds(3))
            {
                await Task.Delay(20, ct);
            }

            if (reference.Events == referenceEvents)
            {
                Assert.Skip($"The injected {hook} input reached no low-level hook (no interactive desktop).");
            }

            engine.HookHealth.Events.ShouldBeGreaterThan(events, $"the reinstalled {hook} hook did not see the injected input");
        }
    }

    [Fact]
    public async Task ReinstallHooksAsync_Faults_WhenCaptureIsNotRunning()
    {
        using var engine = new InputEngine();
        await Should.ThrowAsync<ObjectDisposedException>(engine.ReinstallHooksAsync());

        engine.Start(Self, TimeSpan.FromSeconds(5), installHooks: () => { });
        engine.Dispose();
        await Should.ThrowAsync<ObjectDisposedException>(engine.ReinstallHooksAsync());
    }

    [Fact]
    public async Task HookThreadRespondsAsync_IsNullUntilStarted_ThenFollowsTheHookThread()
    {
        // The agent's liveness answer (#15): null is "capture is off", not a miss.
        var timeout = TimeSpan.FromSeconds(5);
        using var engine = new InputEngine();
        (await engine.HookThreadRespondsAsync(timeout)).ShouldBeNull();

        Should.Throw<InvalidOperationException>(() =>
            engine.Start(Self, timeout, () => throw new InvalidOperationException("fake install failure")));
        (await engine.HookThreadRespondsAsync(timeout)).ShouldBeNull();

        engine.Start(Self, timeout, installHooks: () => { });
        (await engine.HookThreadRespondsAsync(timeout)).ShouldBe(true);

        engine.Dispose();
        (await engine.HookThreadRespondsAsync(timeout)).ShouldBe(false);
    }
}
