using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

/// <summary>
/// Single-profile settings editor. Everything is persisted under the
/// fixed profile name <see cref="DefaultProfileName"/>; the multi-profile
/// concept that used to live here was dropped because it added UI
/// complexity for no real workflow win.
/// </summary>
public sealed partial class ProfilesViewModel : ObservableObject, IAutoRefreshable
{
    private const string FallbackProfileName = "default";

    private readonly PollingDriver _driver;
    private bool _loadedOnce;

    /// <summary>
    /// Name of the profile we edit. Normally mirrors the Service's
    /// currently-active profile so that the UI round-trips through
    /// whatever the user already picked (e.g. "home"); only falls
    /// back to <see cref="FallbackProfileName"/> on fresh installs
    /// where no profile is active yet.
    /// </summary>
    private string _targetProfileName = FallbackProfileName;

    [ObservableProperty] private string _selfName = Environment.MachineName;
    [ObservableProperty] private string _status = string.Empty;
    [ObservableProperty] private string _statusSeverity = "Informational";
    [ObservableProperty] private bool _statusVisible;
    [ObservableProperty] private bool _needsRestart;

    /// <summary>
    /// Becomes <c>true</c> once the first <see cref="LoadFromServiceAsync"/>
    /// has populated the edit fields from disk. The Save command stays
    /// disabled until this flips so an impatient click on an un-hydrated
    /// form can't blank out the user's real profile.
    /// </summary>
    [ObservableProperty]
    private bool _isLoaded;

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

    public ProfilesViewModel()
    {
        _driver = new PollingDriver(TimeSpan.FromSeconds(5), PollAsync);
    }

    public void StartAutoRefresh() => _driver.Start();

    public void StopAutoRefresh() => _driver.Stop();

    private async Task PollAsync()
    {
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var state = await client.GetStateAsync();
            SelfName = state.SelfName;

            // Service is running the profile we're editing → clear the nag.
            if (state.ActiveProfile == _targetProfileName && NeedsRestart)
            {
                NeedsRestart = false;
            }

            if (!_loadedOnce)
            {
                // Bind to whatever the Service considers active so we edit
                // the user's real config instead of an empty "default".
                if (!string.IsNullOrWhiteSpace(state.ActiveProfile))
                {
                    _targetProfileName = state.ActiveProfile!;
                }

                await LoadFromServiceAsync(client);
                _loadedOnce = true;
                IsLoaded = true;
            }
        }
        catch
        {
            // Silent — UI keeps the last-known values while Service is down.
        }
    }

    private async Task LoadFromServiceAsync(OtakKvmServiceClient client)
    {
        var body = await client.GetProfileAsync(_targetProfileName);
        if (body is null)
        {
            return;   // Fresh install, leave fields at their defaults.
        }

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
    }

    [RelayCommand]
    private async Task ReloadAsync()
    {
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            await LoadFromServiceAsync(client);
            SetStatus("保存済みの設定を再読込しました。", "Informational");
        }
        catch (Exception ex)
        {
            SetStatus($"再読込失敗: {ex.GetType().Name}: {ex.Message}", "Error");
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
        if (!IsLoaded)
        {
            SetStatus(
                "保存済み設定の読み込みが完了していません。数秒お待ちください。",
                "Warning");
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
            await client.SaveProfileAsync(_targetProfileName, body);

            // Make sure the profile we just saved becomes the one the Service
            // activates on next start. Idempotent when already active.
            var state = await client.GetStateAsync();
            if (state.ActiveProfile != _targetProfileName)
            {
                await client.SetActiveProfileAsync(_targetProfileName);
            }

            NeedsRestart = true;
            SetStatus("設定を保存しました。反映には Service 再起動が必要です。", "Success");
        }
        catch (Exception ex)
        {
            SetStatus($"保存失敗: {ex.GetType().Name}: {ex.Message}", "Error");
        }
    }

    [RelayCommand]
    private async Task RestartServiceAsync()
    {
        try
        {
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            await client.RestartServiceAsync();
            NeedsRestart = false;
            SetStatus("Service に再起動リクエストを送信しました。", "Informational");
        }
        catch (Exception ex)
        {
            SetStatus($"再起動失敗: {ex.GetType().Name}: {ex.Message}", "Error");
        }
    }

    private void SetStatus(string text, string severity)
    {
        Status = text;
        StatusSeverity = severity;
        StatusVisible = true;
    }
}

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
