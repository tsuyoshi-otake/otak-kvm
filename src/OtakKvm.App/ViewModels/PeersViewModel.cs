using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

public sealed partial class PeersViewModel : ObservableObject, IAutoRefreshable
{
    private static readonly SolidColorBrush BrushOnline =
        Freeze(new SolidColorBrush(Color.FromRgb(0x5A, 0xC8, 0x6A)));
    private static readonly SolidColorBrush BrushOffline =
        Freeze(new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80)));
    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    private readonly PollingDriver _driver;

    [ObservableProperty] private string _selfName = Environment.MachineName;
    [ObservableProperty] private string _invitePin = string.Empty;
    [ObservableProperty] private string _inviteExpiry = string.Empty;
    [ObservableProperty] private bool _hasInvite;
    [ObservableProperty] private bool _pinExpired;

    [ObservableProperty] private string _joinHost = string.Empty;
    [ObservableProperty] private string _joinPort = "15201";
    [ObservableProperty] private string _joinPin = string.Empty;
    [ObservableProperty] private string _joinResult = string.Empty;
    [ObservableProperty] private bool _hasJoinResult;
    [ObservableProperty] private string _joinInfoSeverity = "Informational";

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private int _pairedCount;

    [ObservableProperty] private string _fileTargetHost = string.Empty;
    [ObservableProperty] private string _fileDropStatus = "ファイルをここへドロップして送信";
    [ObservableProperty] private bool _canDrop;

    private DateTimeOffset? _inviteExpiresUtc;

    public ObservableCollection<PairedPeerRow> Peers { get; } = [];

    public PeersViewModel()
    {
        _driver = new PollingDriver(TimeSpan.FromSeconds(3), RefreshAllAsync);
    }

    public void StartAutoRefresh() => _driver.Start();

    public void StopAutoRefresh() => _driver.Stop();

    private async Task RefreshAllAsync()
    {
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));

            var paired = await client.ListPairedPeersAsync();
            var state = await client.GetStateAsync();

            SelfName = state.SelfName;
            CanDrop = paired.Count > 0;

            // Map runtime peer state by fingerprint/id so we can colour the badge.
            var runtimeById = state.Peers.ToDictionary(p => p.Id);

            var incoming = paired.ToDictionary(p => p.FingerprintHex);
            for (var i = Peers.Count - 1; i >= 0; i--)
            {
                if (!incoming.ContainsKey(Peers[i].FingerprintHex))
                {
                    Peers.RemoveAt(i);
                }
            }

            foreach (var p in paired)
            {
                runtimeById.TryGetValue(p.Id, out var rt);
                var row = Peers.FirstOrDefault(r => r.FingerprintHex == p.FingerprintHex);
                if (row is null)
                {
                    Peers.Add(PairedPeerRow.From(p, rt));
                }
                else
                {
                    row.Update(p, rt);
                }
            }

            PairedCount = Peers.Count;
        }
        catch
        {
            // Service is probably down; keep the last-known list.
        }

        UpdateInviteCountdown();
    }

    private void UpdateInviteCountdown()
    {
        if (_inviteExpiresUtc is null)
        {
            return;
        }

        var remaining = _inviteExpiresUtc.Value - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            InviteExpiry = "期限切れ — 再発行してください";
            PinExpired = true;
            HasInvite = false;
        }
        else
        {
            InviteExpiry = $"残り {remaining.Minutes:D2}:{remaining.Seconds:D2}";
            PinExpired = false;
        }
    }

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

    [RelayCommand]
    private async Task BeginInviteAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        InviteExpiry = "PIN を発行中…";
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var inv = await client.BeginInviteAsync(Environment.MachineName);
            InvitePin = inv.Pin;
            _inviteExpiresUtc = inv.ExpiresAtUtc;
            HasInvite = true;
            PinExpired = false;
            UpdateInviteCountdown();
        }
        catch (Exception ex)
        {
            InvitePin = string.Empty;
            InviteExpiry = $"失敗: {ex.Message}";
            HasInvite = false;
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
            JoinInfoSeverity = "Warning";
            HasJoinResult = true;
            return;
        }

        IsBusy = true;
        JoinResult = "接続中…";
        JoinInfoSeverity = "Informational";
        HasJoinResult = true;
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
                JoinInfoSeverity = "Success";
                JoinPin = string.Empty;
                await RefreshAllAsync();
            }
            else
            {
                JoinResult = $"ペアリング失敗: {result.Reason}";
                JoinInfoSeverity = "Error";
            }
        }
        catch (Exception ex)
        {
            JoinResult = $"Join の呼び出しに失敗: {ex.Message}";
            JoinInfoSeverity = "Error";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RefreshPeersAsync() => await RefreshAllAsync();

    [RelayCommand]
    private async Task RemovePeerAsync(PairedPeerRow? row)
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
                PairedCount = Peers.Count;
            }
        }
        catch
        {
            // ignore
        }
    }
}

public sealed partial class PairedPeerRow : ObservableObject
{
    public string FingerprintHex { get; init; } = string.Empty;

    [ObservableProperty] private string _idHex = string.Empty;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _fingerprintShort = string.Empty;
    [ObservableProperty] private string _stateLabel = "オフライン";
    [ObservableProperty] private Brush _stateBrush =
        new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));
    [ObservableProperty] private string _pairedAt = string.Empty;

    public static PairedPeerRow From(PairedPeerSnapshot p, PeerSnapshot? rt)
    {
        var row = new PairedPeerRow
        {
            FingerprintHex = p.FingerprintHex,
            IdHex = $"0x{p.Id:X8}",
        };
        row.Update(p, rt);
        return row;
    }

    public void Update(PairedPeerSnapshot p, PeerSnapshot? rt)
    {
        Name = p.Name;
        FingerprintShort = p.FingerprintHex.Length > 20
            ? p.FingerprintHex[..20] + "…"
            : p.FingerprintHex;
        PairedAt = p.PairedAtUnixSeconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds(p.PairedAtUnixSeconds)
                .LocalDateTime.ToString("yyyy-MM-dd")
            : "—";

        if (rt is null)
        {
            StateLabel = "オフライン";
            StateBrush = FrozenBrush(Color.FromRgb(0x80, 0x80, 0x80));
        }
        else if (rt.State.Equals("Ready", StringComparison.OrdinalIgnoreCase)
            || rt.State.Equals("Running", StringComparison.OrdinalIgnoreCase)
            || rt.State.Equals("Connected", StringComparison.OrdinalIgnoreCase))
        {
            StateLabel = $"オンライン ({rt.State})";
            StateBrush = FrozenBrush(Color.FromRgb(0x5A, 0xC8, 0x6A));
        }
        else
        {
            StateLabel = rt.State;
            StateBrush = FrozenBrush(Color.FromRgb(0xF2, 0xB6, 0x3C));
        }
    }

    private static SolidColorBrush FrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
