using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

public sealed partial class ProfilesViewModel : ObservableObject
{
    [ObservableProperty]
    private ObservableCollection<ProfileRow> _profiles = [];

    [ObservableProperty]
    private ProfileRow? _selected;

    [ObservableProperty]
    private string _status = "プロファイル一覧を取得してください。";

    // Edit form fields — bound two-way to the right-side panel.
    [ObservableProperty] private string _editName = string.Empty;
    [ObservableProperty] private string _editLegacyCompat = "Garage";
    [ObservableProperty] private string _editSecurityCode = string.Empty;
    [ObservableProperty] private string _editSelfNameOverride = string.Empty;
    [ObservableProperty] private int _editLegacyListenPort = 15101;
    [ObservableProperty] private int _editNativeListenPort = 15201;
    [ObservableProperty] private bool _editCaptureInput;
    [ObservableProperty] private bool _editAdvertiseMdns = true;
    [ObservableProperty] private ObservableCollection<OutboundPeerRow> _editPeers = [];
    [ObservableProperty] private ObservableCollection<IpMappingRow> _editIpMappings = [];

    public string[] CompatOptions { get; } = ["Garage", "PowerToys"];

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var list = await client.ListProfilesAsync();
            var state = await client.GetStateAsync();
            Profiles.Clear();
            foreach (var p in list)
            {
                Profiles.Add(new ProfileRow(p.Name, p.IsActive, p.OutboundPeerCount, p.LegacyCompat));
            }

            Status = state.ActiveProfile is null
                ? $"プロファイル数: {list.Count} / アクティブ: (なし — appsettings のみ)"
                : $"プロファイル数: {list.Count} / アクティブ: {state.ActiveProfile}";
        }
        catch (Exception ex)
        {
            Status = $"取得失敗: {ex.GetType().Name}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task LoadSelectedAsync()
    {
        if (Selected is null)
        {
            return;
        }

        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var body = await client.GetProfileAsync(Selected.Name);
            if (body is null)
            {
                Status = $"プロファイル '{Selected.Name}' が見つかりません。";
                return;
            }

            EditName = Selected.Name;
            EditLegacyCompat = body.LegacyCompat;
            EditSecurityCode = body.LegacySecurityCode ?? string.Empty;
            EditSelfNameOverride = body.SelfNameOverride ?? string.Empty;
            EditLegacyListenPort = body.LegacyListenPort;
            EditNativeListenPort = body.NativeListenPort;
            EditCaptureInput = body.CaptureInput;
            EditAdvertiseMdns = body.AdvertiseMdns;
            EditPeers.Clear();
            foreach (var p in body.OutboundLegacyPeers)
            {
                EditPeers.Add(new OutboundPeerRow
                {
                    Host = p.Host,
                    Port = p.Port,
                    Compat = p.Compat ?? string.Empty,
                    SecurityCode = p.SecurityCode ?? string.Empty,
                    DisplayName = p.DisplayName ?? string.Empty,
                });
            }

            EditIpMappings.Clear();
            if (body.IpMappings is not null)
            {
                foreach (var (name, ip) in body.IpMappings)
                {
                    EditIpMappings.Add(new IpMappingRow { MachineName = name, IpAddress = ip });
                }
            }

            Status = $"'{Selected.Name}' を読み込みました。";
        }
        catch (Exception ex)
        {
            Status = $"読み込み失敗: {ex.GetType().Name}: {ex.Message}";
        }
    }

    [RelayCommand]
    private void AddPeerRow() =>
        EditPeers.Add(new OutboundPeerRow { Host = string.Empty, Port = 15101 });

    [RelayCommand]
    private void RemovePeerRow(OutboundPeerRow? row)
    {
        if (row is not null)
        {
            EditPeers.Remove(row);
        }
    }

    [RelayCommand]
    private void AddIpMappingRow() =>
        EditIpMappings.Add(new IpMappingRow { MachineName = string.Empty, IpAddress = string.Empty });

    [RelayCommand]
    private void RemoveIpMappingRow(IpMappingRow? row)
    {
        if (row is not null)
        {
            EditIpMappings.Remove(row);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (string.IsNullOrWhiteSpace(EditName))
        {
            Status = "プロファイル名を入力してください。";
            return;
        }

        try
        {
            var ipMappings = EditIpMappings
                .Where(r => !string.IsNullOrWhiteSpace(r.MachineName)
                    && !string.IsNullOrWhiteSpace(r.IpAddress))
                .ToDictionary(r => r.MachineName, r => r.IpAddress);

            var body = new ProfileBody(
                LegacySecurityCode: string.IsNullOrEmpty(EditSecurityCode) ? null : EditSecurityCode,
                LegacyCompat: EditLegacyCompat,
                LegacyListenPort: EditLegacyListenPort,
                NativeListenPort: EditNativeListenPort,
                CaptureInput: EditCaptureInput,
                AdvertiseMdns: EditAdvertiseMdns,
                SelfNameOverride: string.IsNullOrEmpty(EditSelfNameOverride) ? null : EditSelfNameOverride,
                OutboundLegacyPeers: [.. EditPeers.Select(r => new ProfileOutboundPeer(
                    Host: r.Host,
                    Port: r.Port,
                    Compat: string.IsNullOrEmpty(r.Compat) ? null : r.Compat,
                    SecurityCode: string.IsNullOrEmpty(r.SecurityCode) ? null : r.SecurityCode,
                    DisplayName: string.IsNullOrEmpty(r.DisplayName) ? null : r.DisplayName))],
                IpMappings: ipMappings.Count > 0 ? ipMappings : null);

            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            await client.SaveProfileAsync(EditName, body);
            Status = $"'{EditName}' を保存しました。";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Status = $"保存失敗: {ex.GetType().Name}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ActivateSelectedAsync()
    {
        if (Selected is null)
        {
            return;
        }

        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            await client.SetActiveProfileAsync(Selected.Name);
            Status = $"'{Selected.Name}' をアクティブに設定。Service 再起動で反映します。";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Status = $"アクティブ化失敗: {ex.GetType().Name}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ClearActiveAsync()
    {
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            await client.SetActiveProfileAsync(null);
            Status = "アクティブプロファイルをクリア。再起動で appsettings のみに戻ります。";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Status = $"クリア失敗: {ex.GetType().Name}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        if (Selected is null)
        {
            return;
        }

        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var removed = await client.DeleteProfileAsync(Selected.Name);
            Status = removed ? $"'{Selected.Name}' を削除。" : $"'{Selected.Name}' は存在しません。";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Status = $"削除失敗: {ex.GetType().Name}: {ex.Message}";
        }
    }
}

public sealed record ProfileRow(string Name, bool IsActive, int PeerCount, string Compat);

public sealed partial class OutboundPeerRow : ObservableObject
{
    [ObservableProperty] private string _host = string.Empty;
    [ObservableProperty] private int _port = 15101;
    [ObservableProperty] private string _compat = string.Empty;
    [ObservableProperty] private string _securityCode = string.Empty;
    [ObservableProperty] private string _displayName = string.Empty;
}

public sealed partial class IpMappingRow : ObservableObject
{
    [ObservableProperty] private string _machineName = string.Empty;
    [ObservableProperty] private string _ipAddress = string.Empty;
}
