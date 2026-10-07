using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace OtakKvm.App.Views;

/// <summary>
/// Work-around for WPF-UI 3.x's <c>NavigationView</c>: when a
/// <see cref="ScrollViewer"/> is placed as the root of a hosted
/// <see cref="Page"/>, wheel events sometimes never reach it (the
/// outer navigation frame swallows them). Hooking
/// <see cref="UIElement.PreviewMouseWheel"/> on the outer ScrollViewer
/// and manually advancing the offset makes wheel scrolling behave
/// intuitively.
///
/// Descendant ScrollViewers (inside a ListBox, Matrix palette, etc.)
/// still get a chance to scroll first — we only intercept when the
/// hit-tested source has no scrollable ancestor between itself and the
/// outer ScrollViewer.
/// </summary>
internal static class WheelScrollHelper
{
    public static void Attach(ScrollViewer outer)
    {
        outer.PreviewMouseWheel += OnPreviewMouseWheel;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        var outer = (ScrollViewer)sender;

        // If the wheel event is happening inside a nested ScrollViewer
        // (a ListBox's inner scroller, for instance), let that one
        // handle it first — only take over when the event really has
        // nowhere else to go.
        for (var node = e.OriginalSource as DependencyObject; node != null && node != outer;
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is ScrollViewer inner && inner != outer
                && inner.ScrollableHeight > 0)
            {
                return;
            }
        }

        outer.ScrollToVerticalOffset(outer.VerticalOffset - e.Delta);
        e.Handled = true;
    }
}
