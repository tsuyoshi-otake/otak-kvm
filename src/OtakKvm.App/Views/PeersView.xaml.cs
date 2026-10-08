using System.Windows;
using System.Windows.Controls;
using OtakKvm.App.ViewModels;

namespace OtakKvm.App.Views;

public partial class PeersView : Page
{
    private bool _wheelHooked;

    public PeersView()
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

    private void FileDropZone_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void FileDropZone_Drop(object sender, DragEventArgs e)
    {
        if (DataContext is not PeersViewModel vm
            || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
        {
            return;
        }

        await vm.UploadFilesAsync(paths);
    }
}
