using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using OtakKvm.Ipc;

namespace OtakKvm.App.Views;

public partial class PeersView : Page
{
    private readonly ObservableCollection<PeerRow> _peers = new();

    public PeersView()
    {
        InitializeComponent();
        PeerList.ItemsSource = _peers;
        _ = RefreshPeersAsync();
    }

    private async void OnInviteClick(object sender, RoutedEventArgs e)
    {
        InviteButton.IsEnabled = false;
        InviteExpiryText.Text = string.Empty;
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var inv = await client.BeginInviteAsync(Environment.MachineName);
            InvitePinText.Text = inv.Pin;
            InviteExpiryText.Text = $"有効期限: {inv.ExpiresAtUtc.ToLocalTime():HH:mm:ss} まで";
        }
        catch (Exception ex)
        {
            ShowError($"Invite の発行に失敗: {ex.Message}");
        }
        finally
        {
            InviteButton.IsEnabled = true;
        }
    }

    private async void OnJoinClick(object sender, RoutedEventArgs e)
    {
        JoinButton.IsEnabled = false;
        JoinResultText.Text = "接続中…";
        try
        {
            if (!int.TryParse(JoinPortBox.Text, out var port) || port is < 1 or > 65535)
            {
                JoinResultText.Text = "port は 1–65535 の数値で入力してください。";
                return;
            }

            var host = JoinHostBox.Text?.Trim() ?? string.Empty;
            var pin = JoinPinBox.Text?.Trim() ?? string.Empty;

            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var result = await client.JoinPeerAsync(host, port, pin, Environment.MachineName);
            if (result.Paired)
            {
                JoinResultText.Text = $"ペアリング成功: {result.RemoteName} (fp={result.RemoteFingerprintHex?[..16]}…)";
                JoinPinBox.Text = string.Empty;
                await RefreshPeersAsync();
            }
            else
            {
                JoinResultText.Text = $"ペアリング失敗: {result.Reason}";
            }
        }
        catch (Exception ex)
        {
            JoinResultText.Text = $"Join の呼び出しに失敗: {ex.Message}";
        }
        finally
        {
            JoinButton.IsEnabled = true;
        }
    }

    private async void OnRefreshPeersClick(object sender, RoutedEventArgs e)
    {
        await RefreshPeersAsync();
    }

    private async Task RefreshPeersAsync()
    {
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var paired = await client.ListPairedPeersAsync();
            _peers.Clear();
            foreach (var p in paired)
            {
                _peers.Add(new PeerRow(
                    IdHex: $"0x{p.Id:X8}",
                    Name: p.Name,
                    FingerprintShort: (p.FingerprintHex.Length > 20
                        ? p.FingerprintHex[..20] + "…"
                        : p.FingerprintHex)));
            }
        }
        catch
        {
            // Silently ignore — the page is used even when the Service isn't running.
        }
    }

    private void ShowError(string message)
    {
        ErrorBar.Title = "エラー";
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }

    private sealed record PeerRow(string IdHex, string Name, string FingerprintShort);
}
