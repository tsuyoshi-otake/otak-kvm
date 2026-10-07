using System.ComponentModel;
using OtakKvm.App.Views;
using Wpf.Ui.Controls;

namespace OtakKvm.App;

public partial class MainWindow : FluentWindow
{
    public MainWindow()
    {
        InitializeComponent();
        RootNavigation.Navigated += (_, _) => { };

        // Land on the 全般 page so the main content area isn't blank on
        // first open. Deferred until Loaded so the NavigationView has had
        // a chance to construct its Frame.
        Loaded += (_, _) => RootNavigation.Navigate(typeof(GeneralView));
    }

    public void NavigateTo(string pageName)
    {
        foreach (var item in RootNavigation.MenuItems)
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
