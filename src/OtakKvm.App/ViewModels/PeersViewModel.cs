using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

public sealed partial class PeersViewModel : ObservableObject
{
    [ObservableProperty] private string _invitePin = string.Empty;
    [ObservableProperty] private string _inviteExpiry = string.Empty;

    [ObservableProperty] private string _joinHost = string.Empty;
    [ObservableProperty] private string _joinPort = "15201";
    [ObservableProperty] private string _joinPin = string.Empty;
    [ObservableProperty] private string _joinResult = string.Empty;

    [ObservableProperty] private bool _isBusy;

    [ObservableProperty] private string _fileTargetHost = string.Empty;
    [ObservableProperty] private string _fileDropStatus = "ファイルをここへドロップ";

    public ObservableCollection<PeerRow> Peers { get; } = new();

    public async Task UploadFilesAsync(string[] paths)
    {
        if (paths.Length == 0)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(FileTargetHost))
        {
            FileDropStatus = "宛先ホストを入力してください";
            return;
        }

        FileDropStatus = $"送信中: 0/{paths.Length}";
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var host = FileTargetHost;
            for (int i = 0; i < paths.Length; i++)
            {
                FileDropStatus = $"送信中 ({i + 1}/{paths.Length}): {System.IO.Path.GetFileName(paths[i])}";
                await client.UploadFileAsync(host, paths[i]);
            }
            FileDropStatus = $"{paths.Length} 件送信完了 → {host}";
        }
        catch (Exception ex)
        {
            FileDropStatus = $"送信失敗: {ex.Message}";
        }
    }

    public PeersViewModel()
    {
        _ = RefreshPeersAsync();
    }

    [RelayCommand]
    private async Task BeginInviteAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        InviteExpiry = string.Empty;
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var inv = await client.BeginInviteAsync(Environment.MachineName);
            InvitePin = inv.Pin;
            InviteExpiry = $"有効期限: {inv.ExpiresAtUtc.ToLocalTime():HH:mm:ss} まで";
        }
        catch (Exception ex)
        {
            InvitePin = string.Empty;
            InviteExpiry = $"失敗: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task JoinAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (!int.TryParse(JoinPort, out var port) || port is < 1 or > 65535)
        {
            JoinResult = "port は 1–65535 の数値で入力してください。";
            return;
        }

        IsBusy = true;
        JoinResult = "接続中…";
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var result = await client.JoinPeerAsync(
                JoinHost?.Trim() ?? string.Empty, port,
                JoinPin?.Trim() ?? string.Empty,
                Environment.MachineName);
            if (result.Paired)
            {
                JoinResult = $"ペアリング成功: {result.RemoteName} " +
                    $"(fp={result.RemoteFingerprintHex?[..16]}…)";
                JoinPin = string.Empty;
                await RefreshPeersAsync();
            }
            else
            {
                JoinResult = $"ペアリング失敗: {result.Reason}";
            }
        }
        catch (Exception ex)
        {
            JoinResult = $"Join の呼び出しに失敗: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RefreshPeersAsync()
    {
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var paired = await client.ListPairedPeersAsync();
            Peers.Clear();
            foreach (var p in paired)
            {
                Peers.Add(new PeerRow(
                    IdHex: $"0x{p.Id:X8}",
                    Name: p.Name,
                    FingerprintShort: p.FingerprintHex.Length > 20
                        ? p.FingerprintHex[..20] + "…"
                        : p.FingerprintHex,
                    FingerprintHex: p.FingerprintHex));
            }
        }
        catch
        {
            // Silent fail — page opens even when Service isn't running.
        }
    }

    [RelayCommand]
    private async Task RemovePeerAsync(PeerRow? row)
    {
        if (row is null)
        {
            return;
        }

        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            if (await client.RemovePairedPeerAsync(row.FingerprintHex))
            {
                Peers.Remove(row);
            }
        }
        catch
        {
            // ignore
        }
    }
}

public sealed record PeerRow(
    string IdHex,
    string Name,
    string FingerprintShort,
    string FingerprintHex);
