using System.Windows;
using System.Windows.Controls;

namespace OtakKvm.App.Views;

public partial class PeersView : Page
{
    public PeersView()
    {
        InitializeComponent();
    }

    private void OnAddNativePeerClick(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(
            Window.GetWindow(this),
            "Native ピアの追加は M5 (Native Transport) 完成後に有効になります。",
            "otak-kvm",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void OnAddLegacyPeerClick(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(
            Window.GetWindow(this),
            "Legacy (MWB) ピアの追加は IPC + UI ワイヤリング (M7) 完成後に有効になります。\n\n当面は samples/LegacyInterop/MwbClient を CLI から使ってください。",
            "otak-kvm",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }
}
