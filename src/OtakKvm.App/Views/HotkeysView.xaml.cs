using System.Windows;
using System.Windows.Controls;

namespace OtakKvm.App.Views;

public partial class HotkeysView : Page
{
    private bool _wheelHooked;

    public HotkeysView()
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
    }
}
