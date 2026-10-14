using System.Runtime.InteropServices;
using OtakKvm.Input.Hooks;
using OtakKvm.Input.Interop;

namespace OtakKvm.Input.Tests;

/// <summary>
/// The low-level hook callbacks (#36): an exception never leaves them (the
/// event goes on to Windows and the hook keeps working), and they record when
/// they ran, how long they took and what threw, for the watchdog to report.
/// </summary>
public sealed class HookCallbackTests
{
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_KEYDOWN = 0x0100;

    [Fact]
    public void MouseSinkThatThrows_PassesTheEventOn_AndLaterEventsStillReachIt()
    {
        var health = new HookHealth();
        using var hook = new LowLevelMouseHook(health);
        var calls = 0;
        hook.UseSink(_ =>
        {
            calls++;
            if (calls == 1)
            {
                throw new InvalidOperationException("sink failed");
            }

            return true;
        });

        using var data = Mouse(10, 20);
        hook.Dispatch(WM_MOUSEMOVE, data.Pointer).ShouldBeFalse();   // passed on, not swallowed
        hook.Dispatch(WM_MOUSEMOVE, data.Pointer).ShouldBeTrue();    // the sink decides again

        calls.ShouldBe(2);
        var (count, first) = health.TakeFaults(HookKind.Mouse);
        count.ShouldBe(1);
        first.ShouldBeOfType<InvalidOperationException>();
        health.HasFaults(HookKind.Keyboard).ShouldBeFalse();
    }

    [Fact]
    public void KeyboardSinkThatThrows_PassesTheEventOn_AndLaterEventsStillReachIt()
    {
        var health = new HookHealth();
        using var hook = new LowLevelKeyboardHook(health);
        var calls = 0;
        hook.UseSink(_ =>
        {
            calls++;
            if (calls == 1)
            {
                throw new ArgumentOutOfRangeException("vk");
            }

            return true;
        });

        using var data = Key(0x41);
        hook.Dispatch(WM_KEYDOWN, data.Pointer).ShouldBeFalse();
        hook.Dispatch(WM_KEYDOWN, data.Pointer).ShouldBeTrue();

        calls.ShouldBe(2);
        var (count, first) = health.TakeFaults(HookKind.Keyboard);
        count.ShouldBe(1);
        first.ShouldBeOfType<ArgumentOutOfRangeException>();
        health.HasFaults(HookKind.Mouse).ShouldBeFalse();
    }

    [Fact]
    public void Faults_AreCountedUntilTaken_KeepingTheFirst()
    {
        var health = new HookHealth();
        using var hook = new LowLevelMouseHook(health);
        var n = 0;
        hook.UseSink(_ => throw new InvalidOperationException($"fault {++n}"));
        using var data = Mouse(0, 0);

        for (var i = 0; i < 3; i++)
        {
            hook.Dispatch(WM_MOUSEMOVE, data.Pointer).ShouldBeFalse();
        }

        var (count, first) = health.TakeFaults(HookKind.Mouse);
        count.ShouldBe(3);
        first!.Message.ShouldBe("fault 1");

        health.HasFaults(HookKind.Mouse).ShouldBeFalse();
        health.TakeFaults(HookKind.Mouse).ShouldBe((0L, (Exception?)null));
    }

    [Fact]
    public void SlowCallbacks_AreCounted_WithTheLongest()
    {
        var health = new HookHealth(TimeSpan.FromMilliseconds(20));
        using var hook = new LowLevelKeyboardHook(health);
        var sleepMs = 60;
        hook.UseSink(_ =>
        {
            Thread.Sleep(sleepMs);
            return false;
        });
        using var data = Key(0x41);

        hook.Dispatch(WM_KEYDOWN, data.Pointer);
        sleepMs = 30;
        hook.Dispatch(WM_KEYDOWN, data.Pointer);

        var (count, max) = health.TakeSlow(HookKind.Keyboard);
        count.ShouldBe(2);
        max.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(55));
        health.HasSlow(HookKind.Keyboard).ShouldBeFalse();
        health.HasSlow(HookKind.Mouse).ShouldBeFalse();
    }

    [Fact]
    public void FastCallbacks_AreNotCountedAsSlow()
    {
        var health = new HookHealth(TimeSpan.FromMilliseconds(50));
        using var hook = new LowLevelMouseHook(health);
        hook.UseSink(_ => false);
        using var data = Mouse(1, 1);

        for (var i = 0; i < 100; i++)
        {
            hook.Dispatch(WM_MOUSEMOVE, data.Pointer);
        }

        health.HasSlow(HookKind.Mouse).ShouldBeFalse();
        health.TakeSlow(HookKind.Mouse).Count.ShouldBe(0);
    }

    [Fact]
    public void ACallbackThatThrowsLate_IsStillTimed()
    {
        var health = new HookHealth(TimeSpan.FromMilliseconds(20));
        using var hook = new LowLevelMouseHook(health);
        hook.UseSink(_ =>
        {
            Thread.Sleep(40);
            throw new InvalidOperationException("late");
        });
        using var data = Mouse(1, 1);

        hook.Dispatch(WM_MOUSEMOVE, data.Pointer).ShouldBeFalse();

        health.TakeFaults(HookKind.Mouse).Count.ShouldBe(1);
        health.TakeSlow(HookKind.Mouse).Count.ShouldBe(1);
    }

    [Fact]
    public void Callbacks_AdvanceTheEventCountAndTheLastSeenTick()
    {
        var health = new HookHealth();
        using var mouse = new LowLevelMouseHook(health);
        using var keyboard = new LowLevelKeyboardHook(health);
        mouse.UseSink(_ => false);
        keyboard.UseSink(_ => false);
        using var move = Mouse(1, 1);
        using var key = Key(0x41);
        var before = health.LastSeenTick;
        WaitForTickCountToPass(before, 20);

        mouse.Dispatch(WM_MOUSEMOVE, move.Pointer);
        keyboard.Dispatch(WM_KEYDOWN, key.Pointer);

        health.Events.ShouldBe(2);
        unchecked((int)(health.LastSeenTick - before)).ShouldBeGreaterThanOrEqualTo(20);
    }

    [Fact]
    public void MarkInstalled_MovesTheLastSeenTick_WithoutCountingAnEvent()
    {
        var health = new HookHealth();
        var before = health.LastSeenTick;
        WaitForTickCountToPass(before, 20);

        health.MarkInstalled();

        health.Events.ShouldBe(0);
        unchecked((int)(health.LastSeenTick - before)).ShouldBeGreaterThanOrEqualTo(20);
    }

    // HookHealth stamps Environment.TickCount, which moves in steps of about
    // 15.6 ms, so a 30 ms sleep could advance it by only 16 (PR #51 CI).
    // Wait on that clock itself instead.
    private static void WaitForTickCountToPass(uint start, int milliseconds)
    {
        SpinWait.SpinUntil(() => unchecked(Environment.TickCount - (int)start) >= milliseconds, TimeSpan.FromSeconds(5))
            .ShouldBeTrue();
    }

    [Fact]
    public async Task ARealMouseHook_WhoseSinkThrows_KeepsReceivingInput()
    {
        // The real path: Windows calls the hook, the sink throws, the hook
        // passes the event on and is still there for the next one. Without
        // the guard the exception would cross into user32 and end the process.
        var health = new HookHealth();
        var seen = new SemaphoreSlim(0);
        LowLevelMouseHook? hook = null;
        using var pump = new HookMessageThread();
        pump.Start(_ =>
        {
            hook = new LowLevelMouseHook(health);
            hook.Install(evt =>
            {
                if ((evt.Flags & NativeMethods.LLMHF_INJECTED) == 0)
                {
                    return false;   // the user's own mouse: leave it alone
                }

                seen.Release();
                throw new InvalidOperationException("sink failed");
            });
        });

        try
        {
            if (!SendNudge())
            {
                Assert.Skip("SendInput was refused (no interactive desktop).");
            }

            if (!await seen.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken))
            {
                Assert.Skip("The injected move did not reach the hook (no interactive desktop).");
            }

            SendNudge().ShouldBeTrue();
            (await seen.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).ShouldBeTrue("the hook stopped receiving input after its sink threw");
            health.TakeFaults(HookKind.Mouse).Count.ShouldBeGreaterThanOrEqualTo(2);
        }
        finally
        {
            await pump.InvokeAsync(() => hook?.Dispose()).WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
        }
    }

    /// <summary>
    /// Inject a one-pixel move right and back. A zero-delta move is dropped
    /// before WH_MOUSE_LL, so the hook would never see it.
    /// </summary>
    internal static bool SendNudge()
    {
        NativeMethods.INPUT Move(int dx) => new()
        {
            Type = NativeMethods.INPUT_MOUSE,
            Mi = new NativeMethods.MOUSEINPUT { Dx = dx, DwFlags = NativeMethods.MOUSEEVENTF_MOVE },
        };

        return NativeMethods.SendInput(2, [Move(1), Move(-1)], Marshal.SizeOf<NativeMethods.INPUT>()) == 2;
    }

    /// <summary>
    /// Inject a press and release of virtual key 0xE8, which Windows leaves
    /// unassigned, so no application acts on it.
    /// </summary>
    internal static bool SendUnassignedKey()
    {
        const ushort VK_UNASSIGNED = 0xE8;
        NativeMethods.INPUT Key(uint flags) => new()
        {
            Type = NativeMethods.INPUT_KEYBOARD,
            Ki = new NativeMethods.KEYBDINPUT { WVk = VK_UNASSIGNED, DwFlags = flags },
        };

        return NativeMethods.SendInput(2, [Key(0), Key(NativeMethods.KEYEVENTF_KEYUP)], Marshal.SizeOf<NativeMethods.INPUT>()) == 2;
    }

    private static Native<NativeMethods.MSLLHOOKSTRUCT> Mouse(int x, int y) =>
        new(new NativeMethods.MSLLHOOKSTRUCT { X = x, Y = y, Time = 1 });

    private static Native<NativeMethods.KBDLLHOOKSTRUCT> Key(uint vk) =>
        new(new NativeMethods.KBDLLHOOKSTRUCT { VkCode = vk, Time = 1 });

    /// <summary>A hook payload in unmanaged memory, as Windows passes it.</summary>
    private sealed class Native<T> : IDisposable
        where T : struct
    {
        public Native(T value)
        {
            Pointer = Marshal.AllocHGlobal(Marshal.SizeOf<T>());
            Marshal.StructureToPtr(value, Pointer, false);
        }

        public IntPtr Pointer { get; }

        public void Dispose() => Marshal.FreeHGlobal(Pointer);
    }
}
