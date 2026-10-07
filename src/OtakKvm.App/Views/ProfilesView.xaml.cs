using System.Windows;
using System.Windows.Controls;
using OtakKvm.App.ViewModels;

namespace OtakKvm.App.Views;

public partial class ProfilesView : Page
{
    private bool _wheelHooked;

    public ProfilesView()
    {
        InitializeComponent();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_wheelHooked && Content is ScrollViewer sv)
        {
            WheelScrollHelper.Attach(sv);
            _wheelHooked = true;
        }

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
}
