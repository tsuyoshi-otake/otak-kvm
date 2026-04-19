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

    [ObservableProperty]
    private string _legacyCompatLabel = "互換モード: (未接続)";

    [ObservableProperty]
    private string _legacyStatus = "SecurityCode: ?";

    [ObservableProperty]
    private string _restartStatus = string.Empty;

    [RelayCommand]
    private async Task RestartServiceAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        RestartStatus = "Service に再起動リクエストを送信中...";
        try
        {
            await using (var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2)))
            {
                await client.RestartServiceAsync();
            }

            RestartStatus = "再起動を要求しました。復帰を待機中…";
            // Wait for the old process to exit, then poll until ping returns.
            await Task.Delay(TimeSpan.FromSeconds(1));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var timeout = TimeSpan.FromSeconds(30);
            while (sw.Elapsed < timeout)
            {
                try
                {
                    await using var probe = await OtakKvmServiceClient.ConnectAsync(
                        connectTimeout: TimeSpan.FromSeconds(1));
                    var pong = await probe.PingAsync();
                    if (pong == "pong")
                    {
                        RestartStatus =
                            $"Service 復帰を確認 ({sw.Elapsed.TotalSeconds:F1}s)。";
                        await RefreshAsync();
                        return;
                    }
                }
                catch
                {
                    // still down — keep polling
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500));
            }

            RestartStatus =
                $"タイムアウト ({timeout.TotalSeconds:F0}s)。Service が自動復帰しない場合は手動で起動してください。";
        }
        catch (Exception ex)
        {
            RestartStatus = $"再起動要求失敗: {ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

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
            LegacyCompatLabel = $"互換モード: {status.LegacyCompat}";
            LegacyStatus = status.LegacySecurityCodeConfigured
                ? $"SecurityCode: 設定済 — Service が TCP {status.LegacyEndpoint ?? "(port 未割当)"} で稼働"
                : "SecurityCode: 未設定 — MWB listener は停止中";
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
