using System.Text;
using System.Windows;
using System.Windows.Controls;
using OtakKvm.Ipc;

namespace OtakKvm.App.Views;

public partial class GeneralView : Page
{
    public GeneralView()
    {
        InitializeComponent();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        RefreshButton.IsEnabled = false;
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var status = await client.GetStateAsync();
            ServiceStatusHeader.Text = $"接続済 ({status.SelfName})";
            ServiceStatusDetail.Text = FormatStatus(status);
        }
        catch (Exception ex)
        {
            ServiceStatusHeader.Text = "接続失敗";
            ServiceStatusDetail.Text =
                $"Service IPC (\\\\.\\pipe\\{OtakKvmIpcConstants.PipeName}) に接続できませんでした。\n\n"
                + $"Service が起動していますか?\n\n"
                + $"{ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            RefreshButton.IsEnabled = true;
        }
    }

    private static string FormatStatus(ServiceStatusSnapshot status)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Self ID    : 0x{status.SelfId:X8}");
        sb.AppendLine($"Self Name  : {status.SelfName}");
        sb.AppendLine($"Native     : {status.NativeEndpoint ?? "(disabled)"}");
        sb.AppendLine($"Legacy MWB : {status.LegacyEndpoint ?? "(disabled)"}");
        sb.AppendLine($"mDNS       : {status.MdnsInstance ?? "(disabled)"}");
        sb.AppendLine($"Capture    : {(status.CaptureEnabled ? "enabled" : "disabled")}");
        sb.AppendLine();
        sb.AppendLine($"Peers ({status.Peers.Count}):");
        if (status.Peers.Count == 0)
        {
            sb.AppendLine("  (none attached)");
        }
        else
        {
            foreach (var p in status.Peers)
            {
                sb.AppendLine($"  0x{p.Id:X8} {p.Kind,-7} {p.State,-10} {p.Name}");
            }
        }

        return sb.ToString();
    }
}
