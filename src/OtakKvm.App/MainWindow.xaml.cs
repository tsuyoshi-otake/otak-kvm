using System.ComponentModel;
using System.Windows.Controls;
using OtakKvm.App.Views;
using Wpf.Ui.Controls;

namespace OtakKvm.App;

public partial class MainWindow : FluentWindow
{
    public MainWindow()
    {
        InitializeComponent();

        // The heading is the page's own Title, which is also its menu
        // label, so the two can never disagree.
        RootNavigation.Navigated += (_, args) =>
        {
            if (args.Page is Page { Title: { Length: > 0 } title })
            {
                PageHeader.Text = title;
            }
        };

        // Land on the 全般 page so the main content area isn't blank on
        // first open. Deferred until Loaded so the NavigationView has had
        // a chance to construct its Frame.
        Loaded += (_, _) => RootNavigation.Navigate(typeof(GeneralView));
    }

    /// <summary>
    /// Navigate to the page whose type name is <paramref name="pageName"/>
    /// (e.g. <c>nameof(Views.PeersView)</c>), searching the main and the
    /// footer menu. Unknown names are ignored.
    /// </summary>
    public void NavigateTo(string pageName)
    {
        foreach (var item in RootNavigation.MenuItems.Cast<object>()
                     .Concat(RootNavigation.FooterMenuItems.Cast<object>()))
        {
            if (item is NavigationViewItem navItem
                && navItem.TargetPageType?.Name.Equals(pageName, StringComparison.Ordinal) == true)
            {
                RootNavigation.Navigate(navItem.TargetPageType);
                return;
            }
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing the window only hides it — user exits via tray menu.
        e.Cancel = true;
        Hide();
        base.OnClosing(e);
    }
}
