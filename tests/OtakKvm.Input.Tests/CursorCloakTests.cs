using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.Switching;

namespace OtakKvm.Input.Tests;

/// <summary>
/// The window that hides the local cursor while another machine has the
/// input (#21): a topmost, almost transparent window of its own thread that
/// answers <c>WM_SETCURSOR</c> with no cursor, shown centred on the cursor
/// on hide and hidden on show, whichever thread asks.
/// </summary>
/// <remarks>
/// The window is placed far off every screen, so it never covers the
/// cursor of the person running the tests.
/// </remarks>
public sealed class CursorCloakTests
{
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int GCLP_HCURSOR = -12;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint LWA_ALPHA = 0x00000002;
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const int HTCLIENT = 1;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int IDC_ARROW = 32512;

    private static readonly (int X, int Y) FarAway = (-20000, -20000);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Hide_ShowsATopmostAlmostTransparentWindowCentredOnTheCursor()
    {
        using var cloak = Start(new DiagnosticLogCapture<CursorCloakTests>());
        var window = cloak.Window;
        window.ShouldNotBe(IntPtr.Zero);

        // Created hidden, with the styles that keep it out of the way.
        IsWindowVisible(window).ShouldBeFalse();
        ((uint)(long)GetWindowLongPtrW(window, GWL_STYLE) & WS_POPUP).ShouldBe(WS_POPUP);
        var exStyle = (uint)(long)GetWindowLongPtrW(window, GWL_EXSTYLE);
        (exStyle & WS_EX_TOPMOST).ShouldBe(WS_EX_TOPMOST);
        (exStyle & WS_EX_TOOLWINDOW).ShouldBe(WS_EX_TOOLWINDOW);
        (exStyle & WS_EX_LAYERED).ShouldBe(WS_EX_LAYERED);
        (exStyle & WS_EX_NOACTIVATE).ShouldBe(WS_EX_NOACTIVATE);
        // Transparent to the mouse, it would not be asked for a cursor.
        (exStyle & WS_EX_TRANSPARENT).ShouldBe(0u);
        GetLayeredWindowAttributes(window, out _, out var alpha, out var flags).ShouldBeTrue();
        alpha.ShouldBe((byte)1);
        (flags & LWA_ALPHA).ShouldBe(LWA_ALPHA);
        GetClassLongPtrW(window, GCLP_HCURSOR).ShouldBe(IntPtr.Zero);

        await cloak.SetHiddenAsync(true);

        IsWindowVisible(window).ShouldBeTrue();
        ((uint)(long)GetWindowLongPtrW(window, GWL_EXSTYLE) & WS_EX_TOPMOST).ShouldBe(WS_EX_TOPMOST);
        GetWindowRect(window, out var rect).ShouldBeTrue();
        (rect.Left, rect.Top, rect.Right, rect.Bottom).ShouldBe(
            (FarAway.X - 32, FarAway.Y - 32, FarAway.X + 32, FarAway.Y + 32));

        // The window belongs to the cloak's own named thread, which showing
        // it did not make active.
        uint threadId = 0;
        string? threadName = null;
        var active = IntPtr.MaxValue;
        await cloak.RunOnWindowThreadAsync(() =>
        {
            threadId = GetCurrentThreadId();
            threadName = Thread.CurrentThread.Name;
            active = GetActiveWindow();
        });
        threadName.ShouldBe("otak-kvm cursor cloak");
        GetWindowThreadProcessId(window, out _).ShouldBe(threadId);
        threadId.ShouldNotBe(GetCurrentThreadId());
        active.ShouldNotBe(window);
    }

    [Fact]
    public async Task Show_HidesTheWindow()
    {
        using var cloak = Start(new DiagnosticLogCapture<CursorCloakTests>());
        await cloak.SetHiddenAsync(true);
        IsWindowVisible(cloak.Window).ShouldBeTrue();

        await cloak.SetHiddenAsync(false);

        IsWindowVisible(cloak.Window).ShouldBeFalse();
    }

    [Fact]
    public async Task Window_AnswersNoCursor_AndIsNotActivatedByAClick()
    {
        using var cloak = Start(new DiagnosticLogCapture<CursorCloakTests>());
        var window = cloak.Window;
        var before = IntPtr.Zero;
        var answer = IntPtr.Zero;
        var after = IntPtr.MaxValue;

        // The cursor a thread shows is that thread's, so ask on the window thread.
        await cloak.RunOnWindowThreadAsync(() =>
        {
            _ = SetCursor(LoadCursorW(IntPtr.Zero, IDC_ARROW));
            before = GetCursor();
            answer = SendMessageW(window, WM_SETCURSOR, window, (WM_MOUSEMOVE << 16) | HTCLIENT);
            after = GetCursor();
        });

        before.ShouldNotBe(IntPtr.Zero);
        answer.ShouldBe(1);
        after.ShouldBe(IntPtr.Zero);
        SendMessageW(window, WM_MOUSEACTIVATE, window, (WM_LBUTTONDOWN << 16) | HTCLIENT).ShouldBe(3);
    }

    [Fact]
    public async Task HideAndShow_FromDifferentThreads_EndShownEveryRound()
    {
        // The switcher asks from the hook, bridge and IPC threads; ten rounds
        // stand for ten switches away and back.
        using var cloak = Start(new DiagnosticLogCapture<CursorCloakTests>());
        var window = cloak.Window;
        for (var round = 0; round < 10; round++)
        {
            await Task.Run(() => cloak.SetHiddenAsync(true), TestContext.Current.CancellationToken);
            IsWindowVisible(window).ShouldBeTrue($"round {round}: hidden");

            var other = new Thread(() => cloak.SetHidden(false));
            other.Start();
            other.Join();
            var visible = true;
            await cloak.RunOnWindowThreadAsync(() => visible = IsWindowVisible(window));
            visible.ShouldBeFalse($"round {round}: shown");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requests_AreAppliedInTheOrderTheyWereMade(bool last)
    {
        using var cloak = Start(new DiagnosticLogCapture<CursorCloakTests>());
        for (var i = 0; i < 50; i++)
        {
            cloak.SetHidden(i % 2 == 0);
        }

        cloak.SetHidden(!last);
        await cloak.SetHiddenAsync(last);

        IsWindowVisible(cloak.Window).ShouldBe(last);
    }

    [Fact]
    public async Task Hide_WithoutACursorPosition_LeavesTheWindowHidden_AndLogsIt()
    {
        var log = new DiagnosticLogCapture<CursorCloakTests>();
        (int X, int Y)? position = null;
        using var cloak = Start(log, () => position);

        await cloak.SetHiddenAsync(true);

        IsWindowVisible(cloak.Window).ShouldBeFalse();
        var entry = log.WithId(KvmLogEvents.CursorHideFailed.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Request").ShouldBe("Hide");
        entry.Prop<string>("Step").ShouldBe("CursorPosition");
        entry.Exception.ShouldBeNull();

        position = FarAway;
        await cloak.SetHiddenAsync(true);

        IsWindowVisible(cloak.Window).ShouldBeTrue();
        log.WithId(KvmLogEvents.CursorHideFailed.Id).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(true, "Hide")]
    [InlineData(false, "Show")]
    public async Task ARequestTheWindowRejects_IsLoggedWithItsWin32Error(bool hidden, string request)
    {
        const int ERROR_INVALID_WINDOW_HANDLE = 1400;
        var log = new DiagnosticLogCapture<CursorCloakTests>();
        using var cloak = CursorCloak.TryStart(log, () => FarAway, () => 1, StartTimeout).ShouldNotBeNull();

        await cloak.SetHiddenAsync(hidden);

        var entry = log.WithId(KvmLogEvents.CursorHideFailed.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Request").ShouldBe(request);
        entry.Prop<string>("Step").ShouldBe("SetWindowPos");
        entry.Prop<int>("Win32Error").ShouldBe(ERROR_INVALID_WINDOW_HANDLE);
    }

    [Fact]
    public async Task Hide_AfterTheWindowThreadEnded_IsLoggedOnce_AndNothingAfterDispose()
    {
        var log = new DiagnosticLogCapture<CursorCloakTests>();
        // No window: until the thread ends, a request does nothing.
        var cloak = CursorCloak.TryStart(log, () => FarAway, () => IntPtr.Zero, StartTimeout).ShouldNotBeNull();
        try
        {
            await cloak.RunOnWindowThreadAsync(() => PostQuitMessage(0));
            var watch = Stopwatch.StartNew();
            while (log.WithId(KvmLogEvents.CursorHideFailed.Id).Count == 0 && watch.Elapsed < TimeSpan.FromSeconds(3))
            {
                await cloak.SetHiddenAsync(true);
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }

            var entry = log.WithId(KvmLogEvents.CursorHideFailed.Id).ShouldHaveSingleItem();
            entry.Level.ShouldBe(LogLevel.Warning);
            entry.Prop<string>("Request").ShouldBe("Hide");
            entry.Prop<string>("Step").ShouldBe("WindowThread");
            entry.Prop<int>("Win32Error").ShouldBe(0);
            entry.Exception.ShouldBeOfType<ObjectDisposedException>();
        }
        finally
        {
            cloak.Dispose();
        }

        await cloak.SetHiddenAsync(true);
        log.WithId(KvmLogEvents.CursorHideFailed.Id).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Dispose_DestroysTheWindow_AndLaterRequestsDoNothing()
    {
        var log = new DiagnosticLogCapture<CursorCloakTests>();
        var cloak = Start(log);
        var window = cloak.Window;
        await cloak.SetHiddenAsync(true);
        IsWindowVisible(window).ShouldBeTrue();

        cloak.Dispose();

        // Gone with its window: the cursor is shown again.
        IsWindow(window).ShouldBeFalse();
        cloak.Window.ShouldBe(IntPtr.Zero);
        cloak.SetHidden(true);
        await cloak.SetHiddenAsync(false);
        await cloak.SetHiddenAsync(true);
        log.WithId(KvmLogEvents.CursorHideFailed.Id).ShouldBeEmpty();
        Should.NotThrow(cloak.Dispose);
    }

    [Fact]
    public void TryStart_ReturnsNull_AndLogsIt_WhenTheWindowCannotBeCreated()
    {
        const int ERROR_NOT_ENOUGH_MEMORY = 8;
        var log = new DiagnosticLogCapture<CursorCloakTests>();

        var cloak = CursorCloak.TryStart(
            log, () => FarAway, () => throw new Win32Exception(ERROR_NOT_ENOUGH_MEMORY), StartTimeout);

        cloak.ShouldBeNull();
        var entry = log.WithId(KvmLogEvents.CursorHideUnavailable.Id).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Exception.ShouldBeOfType<Win32Exception>().NativeErrorCode.ShouldBe(ERROR_NOT_ENOUGH_MEMORY);
    }

    [Fact]
    public void TryStart_ReturnsNull_AndLogsIt_WhenCreatingTheWindowHangs()
    {
        var log = new DiagnosticLogCapture<CursorCloakTests>();
        using var release = new ManualResetEventSlim();
        var watch = Stopwatch.StartNew();
        try
        {
            // Released once the timeout has been logged (not after a fixed
            // delay, which a loaded machine can outlast before Start waits),
            // so the window thread ends while TryStart disposes it.
            var cloak = CursorCloak.TryStart(
                new ReleasingLogger(log, release),
                () => FarAway,
                () =>
                {
                    release.Wait(TimeSpan.FromSeconds(5));
                    return IntPtr.Zero;
                },
                TimeSpan.FromMilliseconds(100));

            cloak.ShouldBeNull();
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(4));
            var entry = log.WithId(KvmLogEvents.CursorHideUnavailable.Id).ShouldHaveSingleItem();
            entry.Level.ShouldBe(LogLevel.Warning);
            entry.Exception.ShouldBeOfType<TimeoutException>();
        }
        finally
        {
            release.Set();
        }
    }

    private static CursorCloak Start(ILogger log, Func<(int X, int Y)?>? position = null) =>
        CursorCloak.TryStart(log, position ?? (() => FarAway), createWindow: null, StartTimeout).ShouldNotBeNull();

    /// <summary>Passes everything on and sets <paramref name="release"/> once 3056 is logged.</summary>
    private sealed class ReleasingLogger(ILogger inner, ManualResetEventSlim release) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
            if (eventId.Id == KvmLogEvents.CursorHideUnavailable.Id)
            {
                release.Set();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClassLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetActiveWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetCursor();

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
