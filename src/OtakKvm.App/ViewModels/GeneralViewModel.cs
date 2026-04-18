using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

public sealed partial class GeneralViewModel : ObservableObject
{
    [ObservableProperty]
    private string _statusHeader = "未接続";

    [ObservableProperty]
    private string _statusDetail = "Service に接続されていません。『状態を取得』を押してください。";

    [ObservableProperty]
    private bool _isBusy;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var status = await client.GetStateAsync();
            StatusHeader = $"接続済 ({status.SelfName})";
            StatusDetail = FormatStatus(status);
        }
        catch (Exception ex)
        {
            StatusHeader = "接続失敗";
            StatusDetail =
                $"Service IPC (\\\\.\\pipe\\{OtakKvmIpcConstants.PipeName}) に接続できませんでした。\n\n"
                + $"Service が起動していますか?\n\n"
                + $"{ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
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
