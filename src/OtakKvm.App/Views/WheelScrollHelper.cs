using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace OtakKvm.App.Views;

/// <summary>
/// Passes the mouse wheel on to a page's <see cref="ScrollViewer"/> when the
/// pointer is over a nested control that has its own ScrollViewer but
/// nothing to scroll (the Matrix palette, a single-line text box). A
/// ScrollViewer marks every wheel event handled, even one it cannot use, so
/// without this the page stops scrolling wherever such a control is under
/// the pointer.
/// </summary>
/// <remarks>
/// <para>Anywhere else the page's ScrollViewer scrolls by itself, a nested
/// control that can scroll keeps the wheel, and a popup (an open ComboBox
/// list) is outside the page's visual tree, so its wheel is left alone.</para>
/// <para>The page must set <c>ScrollViewer.CanContentScroll="False"</c>.
/// Otherwise WPF-UI's NavigationView wraps it in a scroller of its own that
/// measures the page at infinite height, so the page's ScrollViewer never
/// has anything to scroll and the wheel does nothing anywhere.</para>
/// </remarks>
internal static class WheelScrollHelper
{
    // ScrollViewer's own line height for physical scrolling.
    private const double LineHeight = 16;

    public static void Attach(ScrollViewer outer)
    {
        outer.PreviewMouseWheel += OnPreviewMouseWheel;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var outer = (ScrollViewer)sender;
        if (e.Handled || !ShouldForward(outer, e.OriginalSource as DependencyObject))
        {
            return;
        }

        // As far per notch as the ScrollViewer itself would go.
        var lines = SystemParameters.WheelScrollLines;
        var step = lines < 0 ? outer.ViewportHeight : LineHeight * lines;
        outer.ScrollToVerticalOffset(outer.VerticalOffset - (e.Delta / (double)Mouse.MouseWheelDeltaForOneLine * step));
        e.Handled = true;
    }

    /// <summary>
    /// Whether a wheel event from <paramref name="source"/> should scroll
    /// <paramref name="outer"/> here: the page can scroll, the source is
    /// inside it, and between them is a ScrollViewer with nothing to scroll
    /// but none that can.
    /// </summary>
    internal static bool ShouldForward(ScrollViewer outer, DependencyObject? source)
    {
        if (outer.ScrollableHeight <= 0)
        {
            return false;
        }

        var blocked = false;
        var node = source;
        while (node is not null && !ReferenceEquals(node, outer))
        {
            if (node is ScrollViewer inner)
            {
                if (inner.ScrollableHeight > 0)
                {
                    return false;   // it scrolls by itself
                }

                blocked = true;
            }

            // A text element (a Run) has no visual parent; its owner does.
            node = node is Visual or Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }

        return node is not null && blocked;
    }
}
