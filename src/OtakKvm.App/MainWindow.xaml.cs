using System.ComponentModel;
using Wpf.Ui.Controls;

namespace OtakKvm.App;

public partial class MainWindow : FluentWindow
{
    public MainWindow()
    {
        InitializeComponent();
        RootNavigation.Navigated += (_, _) => { };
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
