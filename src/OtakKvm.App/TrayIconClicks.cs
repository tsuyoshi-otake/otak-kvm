using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using H.NotifyIcon;
using H.NotifyIcon.Core;

namespace OtakKvm.App;

/// <summary>
/// What a click on the tray icon does: a left click opens the settings
/// window, a right click opens the icon's menu.
/// <para>
/// H.NotifyIcon raises its tray events, and opens its menu, inside the
/// window procedure of its message window, which catches nothing. An
/// exception there crosses the native callback that delivered the shell's
/// message, and Windows ends the process (0xc000041d) before
/// DispatcherUnhandledException or the app log see it (#52). So every
/// action is only queued here and runs from the dispatcher, where
/// <see cref="App"/>'s handler logs a failure and the tray keeps running.
/// </para>
/// </summary>
internal static class TrayIconClicks
{
    public static void Attach(TaskbarIcon icon, Action openWindow)
    {
        // The library would open the menu inside its window procedure.
        icon.MenuActivation = PopupActivationMode.None;
        icon.TrayLeftMouseUp += (_, _) => Queue(icon, openWindow);
        icon.TrayRightMouseUp += (_, _) => Queue(icon, () => OpenMenu(icon));
    }

    private static void Queue(TaskbarIcon icon, Action action) =>
        icon.Dispatcher.BeginInvoke(() =>
        {
            // A click that arrived just before the app disposed the icon
            // (it is exiting) does nothing.
            if (!icon.IsDisposed)
            {
                action();
            }
        });

    private static void OpenMenu(TaskbarIcon icon)
    {
        if (icon.ContextMenu is not { } menu)
        {
            return;
        }

        // At the mouse pointer, as the library placed it.
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;

        // A tray menu whose window is not in front stays open when the user
        // clicks elsewhere (the library does the same).
        if (PresentationSource.FromVisual(menu) is HwndSource source)
        {
            WindowUtilities.SetForegroundWindow(source.Handle);
        }
    }
}
