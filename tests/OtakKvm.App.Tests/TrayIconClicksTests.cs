using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Threading;
using H.NotifyIcon;
using H.NotifyIcon.Core;

namespace OtakKvm.App.Tests;

/// <summary>
/// #52: H.NotifyIcon handles the shell's tray callback inside the raw window
/// procedure of its message window, which catches nothing; an exception
/// there ended the tray App (0xc000041d) without a log entry. These tests
/// send that callback to the real message window, as Explorer does, and
/// check that a click only queues its work on the dispatcher.
/// </summary>
public sealed class TrayIconClicksTests
{
    // H.NotifyIcon registers its icon with WM_USER as the callback message;
    // with NOTIFYICON_VERSION_4 the event is in lParam and the point in wParam.
    private const uint TrayCallback = 0x0400;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;

    [Fact]
    public void RightClick_OpensTheMenu_OnlyAfterTheWindowProcedureReturned()
    {
        var (openWhenSendReturned, openAfterQueue) = LogViewModelTests.OnStaThread(() =>
        {
            var menu = MenuWithOneItem();
            using var tray = TestTray.Create(menu, openWindow: () => { });

            tray.Send(WM_RBUTTONUP);
            var whenSendReturned = menu.IsOpen;
            RunQueued();
            var afterQueue = menu.IsOpen;
            menu.IsOpen = false;
            return (whenSendReturned, afterQueue);
        });

        openWhenSendReturned.ShouldBeFalse();
        openAfterQueue.ShouldBeTrue();
    }

    [Fact]
    public void LeftClick_OpensTheWindow_OnlyAfterTheWindowProcedureReturned()
    {
        var (whenSendReturned, afterQueue) = LogViewModelTests.OnStaThread(() =>
        {
            var opened = 0;
            using var tray = TestTray.Create(MenuWithOneItem(), openWindow: () => opened++);

            tray.Send(WM_LBUTTONUP);
            var countWhenSendReturned = opened;
            RunQueued();
            return (countWhenSendReturned, opened);
        });

        whenSendReturned.ShouldBe(0);
        afterQueue.ShouldBe(1);
    }

    [Fact]
    public void AnActionThatThrows_ReachesTheDispatcher_NotTheWindowProcedure()
    {
        var (sendThrew, reported) = LogViewModelTests.OnStaThread(() =>
        {
            Exception? reported = null;
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) =>
            {
                reported = e.Exception;
                e.Handled = true;
            };
            using var tray = TestTray.Create(
                MenuWithOneItem(),
                openWindow: () => throw new InvalidOperationException("probe"));

            var threw = false;
            try
            {
                tray.Send(WM_LBUTTONUP);
            }
            catch
            {
                threw = true;
            }

            RunQueued();
            return (threw, reported);
        });

        sendThrew.ShouldBeFalse();
        reported.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("probe");
    }

    [Fact]
    public void ClicksQueuedBeforeTheIconWasDisposed_DoNothing()
    {
        var (opened, menuOpen) = LogViewModelTests.OnStaThread(() =>
        {
            var opened = 0;
            var menu = MenuWithOneItem();
            var tray = TestTray.Create(menu, openWindow: () => opened++);

            tray.Send(WM_LBUTTONUP);
            tray.Send(WM_RBUTTONUP);
            tray.Dispose();
            RunQueued();
            var open = menu.IsOpen;
            menu.IsOpen = false;
            return (opened, open);
        });

        opened.ShouldBe(0);
        menuOpen.ShouldBeFalse();
    }

    private static ContextMenu MenuWithOneItem()
    {
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "item" });
        return menu;
    }

    /// <summary>Runs everything queued on this thread's dispatcher above Background.</summary>
    private static void RunQueued() =>
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.Background);

    /// <summary>
    /// A TaskbarIcon with only its hidden message window: nothing is added
    /// to the notification area.
    /// </summary>
    private sealed class TestTray : IDisposable
    {
        private readonly TaskbarIcon _icon;
        private readonly nint _window;

        private TestTray(TaskbarIcon icon)
        {
            _icon = icon;
            _window = icon.TrayIcon.MessageWindow.Handle;
        }

        public static TestTray Create(ContextMenu menu, Action openWindow)
        {
            var icon = new TaskbarIcon { ContextMenu = menu };
            TrayIconClicks.Attach(icon, openWindow);

            // The version a created icon negotiates with the shell, so the
            // window reads the point from wParam instead of GetCursorPos.
            icon.TrayIcon.MessageWindow.Create();
            icon.TrayIcon.MessageWindow.Version = IconVersion.Vista;
            return new TestTray(icon);
        }

        public void Send(int mouseMessage)
        {
            const int x = 100, y = 100;
            SendMessageW(_window, TrayCallback, (y << 16) | x, mouseMessage);
        }

        public void Dispose() => _icon.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hWnd, uint msg, nint wParam, nint lParam);
}
