using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Xml.Linq;
using OtakKvm.App.Views;

namespace OtakKvm.App.Tests;

public class WheelScrollTests
{
    // ---- every page opts out of NavigationView's scroller -----------------------

    [Fact]
    public void EveryPage_TurnsOffContentScrolling_SoItsOwnScrollViewerGetsTheWheel()
    {
        // WPF-UI's NavigationView wraps a page whose CanContentScroll is true
        // (the default) in a scroller measured at infinite height, so the
        // page's own ScrollViewer never has anything to scroll.
        var xamlByClass = Directory
            .EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "OtakKvm.App"), "*.xaml", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(p => XDocument.Load(p).Root!)
            .Where(root => root.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml")) is not null)
            .ToDictionary(root => root.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Value);

        var pages = typeof(LogView).Assembly.GetTypes()
            .Where(t => typeof(Page).IsAssignableFrom(t) && !t.IsAbstract)
            .Select(t => t.FullName!)
            .ToArray();

        pages.ShouldNotBeEmpty();
        var missing = pages
            .Where(name => !xamlByClass.TryGetValue(name, out var root)
                || (string?)root.Attribute("ScrollViewer.CanContentScroll") != "False")
            .ToArray();
        missing.ShouldBeEmpty();
    }

    // ---- WheelScrollHelper --------------------------------------------------------

    [Fact]
    public void Wheel_OverANestedListWithNothingToScroll_ScrollsThePage()
    {
        var (handled, offset) = LogViewModelTests.OnStaThread(() =>
        {
            var page = new TestPage();
            var handled = page.Wheel(TestPage.FirstItem(page.ShortList));
            page.Outer.UpdateLayout();
            return (handled, page.Outer.VerticalOffset);
        });

        handled.ShouldBeTrue();
        offset.ShouldBeGreaterThan(0);
    }

    [Fact]
    public void Wheel_OverPlainContent_IsLeftToThePageScrollViewer()
    {
        var handled = LogViewModelTests.OnStaThread(() =>
        {
            var page = new TestPage();
            return page.Wheel(page.Filler);
        });

        handled.ShouldBeFalse();
    }

    [Fact]
    public void Wheel_OverANestedListThatCanScroll_StaysWithThatList()
    {
        var (handled, offset) = LogViewModelTests.OnStaThread(() =>
        {
            var page = new TestPage();
            var handled = page.Wheel(TestPage.FirstItem(page.LongList));
            page.Outer.UpdateLayout();
            return (handled, page.Outer.VerticalOffset);
        });

        handled.ShouldBeFalse();
        offset.ShouldBe(0);
    }

    [Fact]
    public void Wheel_InsideAPopup_IsLeftAlone()
    {
        var handled = LogViewModelTests.OnStaThread(() =>
        {
            var page = new TestPage();
            return page.Wheel(page.PopupContent);
        });

        handled.ShouldBeFalse();
    }

    [Fact]
    public void Wheel_WhenThePageFitsTheWindow_IsNotTaken()
    {
        var handled = LogViewModelTests.OnStaThread(() =>
        {
            var page = new TestPage(fillerHeight: 10);
            return page.Wheel(TestPage.FirstItem(page.ShortList));
        });

        handled.ShouldBeFalse();
    }

    // ---- helpers -----------------------------------------------------------------

    /// <summary>
    /// A 200 px page ScrollViewer holding tall filler, a list that fits (its
    /// own ScrollViewer has nothing to scroll), a 50 px list that scrolls,
    /// and a closed popup with a ScrollViewer in it.
    /// </summary>
    private sealed class TestPage
    {
        public TestPage(double fillerHeight = 1000)
        {
            Filler = new Border { Height = fillerHeight };
            ShortList = new ListBox { ItemsSource = new[] { "a", "b" } };
            LongList = new ListBox { Height = 50, ItemsSource = Enumerable.Range(0, 20).Select(i => $"item {i}").ToArray() };
            // Laid out by hand so its template (and the ScrollViewer's
            // visual parent chain) exists while the popup is closed.
            PopupContent = new Border { Height = 10 };
            var popupScroller = new ScrollViewer { Content = PopupContent };
            var popup = new Popup { Child = popupScroller };
            popupScroller.Measure(new Size(100, 100));
            popupScroller.Arrange(new Rect(0, 0, 100, 100));

            var panel = new StackPanel();
            panel.Children.Add(ShortList);
            panel.Children.Add(LongList);
            panel.Children.Add(popup);
            panel.Children.Add(Filler);

            Outer = new ScrollViewer { Height = 200, Width = 300, Content = panel };
            WheelScrollHelper.Attach(Outer);
            Outer.Measure(new Size(300, 200));
            Outer.Arrange(new Rect(0, 0, 300, 200));
            Outer.UpdateLayout();
        }

        public ScrollViewer Outer { get; }

        public Border Filler { get; }

        public ListBox ShortList { get; }

        public ListBox LongList { get; }

        public Border PopupContent { get; }

        /// <summary>The first item, which sits inside the list's own ScrollViewer.</summary>
        public static UIElement FirstItem(ListBox list) =>
            (UIElement)list.ItemContainerGenerator.ContainerFromIndex(0).ShouldNotBeNull();

        /// <summary>Raises one wheel notch down over <paramref name="target"/>; returns whether it was handled.</summary>
        public bool Wheel(UIElement target)
        {
            var e = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -Mouse.MouseWheelDeltaForOneLine)
            {
                RoutedEvent = UIElement.PreviewMouseWheelEvent,
            };
            target.RaiseEvent(e);
            return e.Handled;
        }
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "otak-kvm.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException(
            $"otak-kvm.sln not found above {AppContext.BaseDirectory}; run the tests from a repository checkout.");
    }
}
