using System.Windows;
using System.Windows.Controls;
using OtakKvm.App.ViewModels;

namespace OtakKvm.App.Views;

public partial class LogView : Page
{
    /// <summary>Tolerance (in list rows) for "the view is at the bottom".</summary>
    private const double BottomToleranceRows = 1;

    // True while the view sits at the bottom, so new lines scroll into view.
    // Scrolling up (wheel, scrollbar, keys) turns it off; coming back to the
    // bottom, or "最新を表示", turns it on again.
    private bool _followTail = true;

    public LogView()
    {
        InitializeComponent();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is IAutoRefreshable r)
        {
            r.StartAutoRefresh();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is IAutoRefreshable r)
        {
            r.StopAutoRefresh();
        }
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer scroller)
        {
            return;
        }

        if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0)
        {
            // The list grew, shrank or was resized: keep following the end if we were.
            if (_followTail)
            {
                scroller.ScrollToEnd();
            }

            return;
        }

        // The user (or ScrollToEnd) moved the view.
        _followTail = e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - BottomToleranceRows;
    }

    private void OnShowLatest(object sender, RoutedEventArgs e)
    {
        _followTail = true;
        if (LogList.Items.Count > 0)
        {
            LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
        }
    }
}
