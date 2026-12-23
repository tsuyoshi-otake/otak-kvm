using System.Windows;
using System.Windows.Threading;

namespace OtakKvm.App.ViewModels;

/// <summary>
/// Contract a ViewModel can implement to opt into page-scoped polling.
/// The owning <see cref="System.Windows.Controls.Page"/> wires its
/// Loaded/Unloaded events to <see cref="StartAutoRefresh"/> and
/// <see cref="StopAutoRefresh"/>, so the timer runs only while the
/// page is on screen.
/// </summary>
public interface IAutoRefreshable
{
    void StartAutoRefresh();
    void StopAutoRefresh();
}

/// <summary>
/// Shared DispatcherTimer helper used by settings ViewModels to poll
/// the Service at a steady cadence. Kicks the initial refresh
/// synchronously on <see cref="Start"/> so the UI never renders a
/// "(unknown)" placeholder — the first paint already has data. Ticks are
/// skipped while the app's window is minimized (#81): a page stays loaded
/// then, but nobody sees it. The next tick after a restore refreshes it.
/// </summary>
internal sealed class PollingDriver
{
    private readonly DispatcherTimer _timer;
    private readonly Func<Task> _tick;

    private readonly Func<bool> _isMinimized;

    public PollingDriver(TimeSpan interval, Func<Task> tick, Func<bool>? isMinimized = null)
    {
        _tick = tick;
        _isMinimized = isMinimized ?? IsAppMinimized;
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = interval,
        };
        _timer.Tick += async (_, _) =>
        {
            if (!_isMinimized())
            {
                await SafeTickAsync();
            }
        };
    }

    private static bool IsAppMinimized() =>
        Application.Current?.MainWindow is { WindowState: WindowState.Minimized };

    public void Start()
    {
        if (_timer.IsEnabled)
        {
            return;
        }

        _timer.Start();
        _ = SafeTickAsync();
    }

    public void Stop() => _timer.Stop();

    private async Task SafeTickAsync()
    {
        try
        {
            await _tick();
        }
        catch
        {
            // Polling errors are surfaced through the VM's status fields,
            // not propagated — an unhandled exception here would tear
            // down the dispatcher.
        }
    }
}
