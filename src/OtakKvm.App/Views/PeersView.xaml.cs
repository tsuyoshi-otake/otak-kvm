using System.Windows;
using System.Windows.Controls;
using OtakKvm.App.ViewModels;

namespace OtakKvm.App.Views;

public partial class PeersView : Page
{
    public PeersView()
    {
        InitializeComponent();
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

        var paths = (string[])e.Data.GetData(DataFormats.FileDrop);
        await vm.UploadFilesAsync(paths);
    }
}
