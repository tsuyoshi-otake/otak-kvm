using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

/// <summary>
/// Editor for the Service's named configuration profiles: pick a profile,
/// edit it, save it, make it the one the Service loads at its next start.
/// </summary>
/// <remarks>
/// <para>
/// Nothing a profile holds is hot-reloaded. "Active" only means "the profile
/// the Service will load when it starts", so a save or an activation raises
/// <see cref="NeedsRestart"/> and that notice is cleared by exactly one thing:
/// a restart driven from this page that ends with
/// <see cref="RestartOutcome.Restarted"/>. Polling never clears it, because
/// seeing the saved profile marked active says nothing about what is running.
/// </para>
/// <para>
/// The edit fields belong to the user once the first profile is loaded:
/// polling refreshes the profile list and the Service state only, and every
/// action that would replace the fields (reload, switch, create, delete of
/// the profile being edited) asks first while <see cref="IsDirty"/>.
/// </para>
/// </remarks>
public sealed partial class ProfilesViewModel : ObservableObject, IAutoRefreshable
{
    /// <summary>Name proposed when the Service has no profile at all.</summary>
    internal const string FallbackProfileName = "default";

    /// <summary>
    /// Minimum MWB security-code length: the rule the Service enforces too
    /// (<see cref="SecurityCodeRules"/>).
    /// </summary>
    internal const int MinSecurityCodeLength = SecurityCodeRules.MinLength;

    private const int MaxProfileNameLength = 32;   // ProfileStore.ValidateName

    private static readonly HashSet<string> EditFieldNames =
    [
        nameof(EditLegacyCompat),
        nameof(EditSecurityCode),
        nameof(EditSecurityCodeStored),
        nameof(EditSelfNameOverride),
        nameof(EditLegacyListenPort),
        nameof(EditNativeListenPort),
        nameof(EditCaptureInput),
        nameof(EditAdvertiseMdns),
    ];

    private readonly PollingDriver _driver;
    private bool _refreshing;
    private bool _suppressDirty;
    private bool _validationShown;
    private string _baseline = string.Empty;
    private string? _activeProfileName;

    [ObservableProperty] private string _selfName = Environment.MachineName;

    // ---- Result banner for the last action ----
    [ObservableProperty] private string _status = string.Empty;
    [ObservableProperty] private string _statusTitle = string.Empty;
    [ObservableProperty] private string _statusSeverity = "Informational";
    [ObservableProperty] private bool _statusVisible;

    // ---- Connection to the Service (set by refresh only) ----
    [ObservableProperty] private string _connectionError = string.Empty;
    [ObservableProperty] private bool _hasConnectionError;
    [ObservableProperty] private bool _isRefreshing;

    // ---- Restart ----
    [ObservableProperty] private bool _needsRestart;
    [ObservableProperty] private bool _isRestarting;
    [ObservableProperty] private string _restartProgress = string.Empty;
    [ObservableProperty] private bool _canRestart = true;

    /// <summary>
    /// True once the edit fields hold a profile read from the Service (or a
    /// fresh one when the Service has none). Save stays unavailable until
    /// then so an un-hydrated form can never overwrite a real profile.
    /// </summary>
    [ObservableProperty] private bool _isLoaded;

    [ObservableProperty] private bool _showLoading = true;
    [ObservableProperty] private bool _showNoProfiles;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _canSave;
    [ObservableProperty] private string _saveDisabledReason = string.Empty;

    // ---- Which profile is being edited ----
    [ObservableProperty] private string _editingProfileName = FallbackProfileName;
    [ObservableProperty] private bool _isNewProfile;
    [ObservableProperty] private bool _isEditingActive;
    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private bool _hasProfiles;
    [ObservableProperty] private string _newProfileName = string.Empty;
    [ObservableProperty] private string _newProfileNameError = string.Empty;

    // ---- Edit fields ----
    [ObservableProperty] private string _editLegacyCompat = "Garage";
    [ObservableProperty] private string _editSecurityCode = string.Empty;

    /// <summary>
    /// The Service holds a shared code for this profile. It never sends the
    /// code back (getProfile returns only "is set"), so the box stays empty
    /// and an empty box on save means "keep it".
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SecurityCodePlaceholder))]
    private bool _editSecurityCodeStored;
    [ObservableProperty] private string _editSelfNameOverride = string.Empty;
    [ObservableProperty] private int _editLegacyListenPort = 15101;
    [ObservableProperty] private int _editNativeListenPort = 15201;
    [ObservableProperty] private bool _editCaptureInput;
    [ObservableProperty] private bool _editAdvertiseMdns = true;

    // ---- Validation (empty string = no problem) ----
    [ObservableProperty] private string _securityCodeError = string.Empty;
    [ObservableProperty] private string _portsError = string.Empty;
    [ObservableProperty] private string _peersError = string.Empty;
    [ObservableProperty] private string _mappingsError = string.Empty;
    [ObservableProperty] private bool _hasValidationErrors;

    public IReadOnlyList<LegacyCompatOption> CompatOptions => LegacyCompatPresentation.Options;

    public ObservableCollection<ProfileListItem> Profiles { get; } = [];

    public ObservableCollection<OutboundPeerRow> EditPeers { get; } = [];

    public ObservableCollection<IpMappingRow> EditIpMappings { get; } = [];

    public ProfilesViewModel()
    {
        _driver = new PollingDriver(TimeSpan.FromSeconds(5), RefreshCoreAsync);
        EditPeers.CollectionChanged += OnRowsChanged;
        EditIpMappings.CollectionChanged += OnRowsChanged;
        UpdateGates();
    }

    public void StartAutoRefresh() => _driver.Start();

    public void StopAutoRefresh() => _driver.Stop();

    // ------------------------------------------------------------------
    // Refresh
    // ------------------------------------------------------------------

    /// <summary>"再試行" / manual refresh: reconnect, re-read the profile list and state.</summary>
    [RelayCommand]
    private Task RefreshAsync() => RefreshCoreAsync();

    private async Task RefreshCoreAsync()
    {
        // One refresh at a time, and none while a restart is deliberately
        // taking the Service down (that would only flash a connection error).
        if (_refreshing || IsRestarting)
        {
            return;
        }

        _refreshing = true;
        IsRefreshing = true;
        try
        {
            await using var client = await ServiceConnection.ConnectAsync();
            var summaries = await SyncFromServiceAsync(client);
            if (!IsLoaded)
            {
                await LoadInitialProfileAsync(client, summaries);
            }

            ConnectionError = string.Empty;
        }
        catch (Exception ex)
        {
            // Never keep showing a list that may no longer be true; the edit
            // fields stay, they are the user's unsaved work.
            Profiles.Clear();
            HasProfiles = false;
            ConnectionError = FriendlyError.Describe(ex);
        }
        finally
        {
            IsRefreshing = false;
            _refreshing = false;
        }
    }

    private async Task<IReadOnlyList<ProfileSummary>> SyncFromServiceAsync(OtakKvmServiceClient client)
    {
        var state = await client.GetStateAsync();
        var summaries = await client.ListProfilesAsync();
        SelfName = state.SelfName;
        LockedSettingsNotice = DescribeLockedSettings(state.LockedSettings);
        _activeProfileName = string.IsNullOrWhiteSpace(state.ActiveProfile) ? null : state.ActiveProfile;
        ApplyProfileList(summaries);
        return summaries;
    }

    /// <summary>
    /// Re-sync after a successful change. The change itself already
    /// succeeded, so a failure here is left to the next poll to report.
    /// </summary>
    private async Task<IReadOnlyList<ProfileSummary>?> TrySyncAsync(OtakKvmServiceClient client)
    {
        try
        {
            return await SyncFromServiceAsync(client);
        }
        catch
        {
            return null;
        }
    }

    private async Task LoadInitialProfileAsync(
        OtakKvmServiceClient client, IReadOnlyList<ProfileSummary> summaries)
    {
        await LoadProfileAsync(client, PickProfileToEdit(summaries));
        IsLoaded = true;
    }

    /// <summary>The active profile, else the first one, else a fresh "default".</summary>
    private string PickProfileToEdit(IReadOnlyList<ProfileSummary> summaries) =>
        _activeProfileName ?? summaries.FirstOrDefault()?.Name ?? FallbackProfileName;

    private void ApplyProfileList(IReadOnlyList<ProfileSummary> summaries)
    {
        var sameNames = Profiles.Count == summaries.Count
            && Profiles.Select(p => p.Name).SequenceEqual(summaries.Select(s => s.Name));
        if (!sameNames)
        {
            Profiles.Clear();
            foreach (var s in summaries)
            {
                Profiles.Add(new ProfileListItem(s.Name));
            }
        }

        for (var i = 0; i < summaries.Count; i++)
        {
            Profiles[i].Detail = $"MWB 互換モード: {LegacyCompatPresentation.Label(summaries[i].LegacyCompat)} ／ 接続先 {summaries[i].OutboundPeerCount} 件";
        }

        HasProfiles = Profiles.Count > 0;
        RefreshProfileFlags();
    }

    private void RefreshProfileFlags()
    {
        foreach (var p in Profiles)
        {
            p.IsActive = string.Equals(p.Name, _activeProfileName, StringComparison.Ordinal);
            p.IsEditing = !IsNewProfile
                && string.Equals(p.Name, EditingProfileName, StringComparison.Ordinal);
        }

        IsEditingActive = string.Equals(EditingProfileName, _activeProfileName, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------
    // Loading a profile into the edit fields
    // ------------------------------------------------------------------

    /// <returns><c>true</c> when the Service has a profile with that name.</returns>
    private async Task<bool> LoadProfileAsync(OtakKvmServiceClient client, string name)
    {
        var body = await client.GetProfileAsync(name);
        ApplyBody(name, body);
        return body is not null;
    }

    /// <summary>Fill the edit fields from <paramref name="body"/>, or defaults when it is null (a new profile).</summary>
    private void ApplyBody(string name, ProfileBody? body)
    {
        _suppressDirty = true;
        try
        {
            EditingProfileName = name;
            IsNewProfile = body is null;

            EditLegacyCompat = body?.LegacyCompat ?? "Garage";
            EditSecurityCode = body?.LegacySecurityCode ?? string.Empty;
            EditSecurityCodeStored = body?.LegacySecurityCodeSet ?? false;
            EditSelfNameOverride = body?.SelfNameOverride ?? string.Empty;
            EditLegacyListenPort = body?.LegacyListenPort ?? 15101;
            EditNativeListenPort = body?.NativeListenPort ?? 15201;
            EditCaptureInput = body?.CaptureInput ?? false;
            EditAdvertiseMdns = body?.AdvertiseMdns ?? true;

            EditPeers.Clear();
            if (body is not null)
            {
                foreach (var p in body.OutboundLegacyPeers)
                {
                    EditPeers.Add(new OutboundPeerRow(p.SecurityCodeSet ? (p.Host, p.Port) : null)
                    {
                        Host = p.Host,
                        PortText = p.Port.ToString(CultureInfo.InvariantCulture),
                        Compat = p.Compat ?? string.Empty,
                        SecurityCode = p.SecurityCode ?? string.Empty,
                        DisplayName = p.DisplayName ?? string.Empty,
                    });
                }
            }

            EditIpMappings.Clear();
            if (body?.IpMappings is not null)
            {
                foreach (var (machine, address) in body.IpMappings)
                {
                    EditIpMappings.Add(new IpMappingRow { MachineName = machine, IpAddress = address });
                }
            }
        }
        finally
        {
            _suppressDirty = false;
        }

        _baseline = BuildSnapshot();
        IsDirty = false;
        ClearValidation();
        RefreshProfileFlags();
    }

    // ------------------------------------------------------------------
    // Commands: profile list
    // ------------------------------------------------------------------

    /// <summary>Reload the profile being edited from the Service, discarding unsaved edits after asking.</summary>
    [RelayCommand]
    private async Task ReloadAsync()
    {
        if (!IsLoaded)
        {
            await RefreshCoreAsync();
            return;
        }

        if (IsBusy)
        {
            return;
        }

        if (IsDirty && !await ConfirmDiscardAsync(
                "未保存の変更があります。再読み込みすると、変更は失われます。", "破棄して再読み込み"))
        {
            return;
        }

        var name = EditingProfileName;
        await RunBusyAsync(async client =>
        {
            var found = await LoadProfileAsync(client, name);
            await TrySyncAsync(client);
            if (found)
            {
                SetStatus("保存済みの設定を再読み込みしました。", "Informational");
            }
            else
            {
                SetStatus($"プロファイル「{name}」はまだ保存されていません。初期値に戻しました。", "Warning");
            }
        });
    }

    /// <summary>Switch the editor to another profile.</summary>
    [RelayCommand]
    private async Task EditProfileAsync(ProfileListItem? item)
    {
        if (item is null || IsBusy || !IsLoaded || item.IsEditing)
        {
            return;
        }

        if (IsDirty && !await ConfirmDiscardAsync(
                "未保存の変更があります。別のプロファイルに切り替えると、変更は失われます。", "破棄して切り替え"))
        {
            return;
        }

        var name = item.Name;
        await RunBusyAsync(async client =>
        {
            var found = await LoadProfileAsync(client, name);
            if (!found)
            {
                SetStatus($"プロファイル「{name}」はサービス上に見つかりませんでした。", "Warning");
                await TrySyncAsync(client);
            }
        });
    }

    /// <summary>Start a new, still unsaved profile with default values.</summary>
    [RelayCommand]
    private async Task CreateProfileAsync()
    {
        if (!IsLoaded || IsBusy)
        {
            return;
        }

        var name = NewProfileName.Trim();
        var problem = DescribeProfileNameProblem(name);
        if (problem is null
            && Profiles.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            problem = "同じ名前のプロファイルが既にあります。";
        }

        NewProfileNameError = problem ?? string.Empty;
        if (problem is not null)
        {
            return;
        }

        if (IsDirty && !await ConfirmDiscardAsync(
                "未保存の変更があります。新しいプロファイルを作ると、変更は失われます。", "破棄して作成"))
        {
            return;
        }

        ApplyBody(name, null);
        NewProfileName = string.Empty;
        SetStatus(
            $"新しいプロファイル「{name}」を編集しています。「保存」するまでサービスには保存されません。",
            "Informational");
    }

    /// <summary>Make a profile the one the Service loads at its next start.</summary>
    [RelayCommand]
    private async Task ActivateProfileAsync(ProfileListItem? item)
    {
        if (item is null || IsBusy || !IsLoaded)
        {
            return;
        }

        if (item.IsEditing && IsDirty)
        {
            SetStatus(
                "未保存の変更があります。先に「保存」するか、「再読み込み」で変更を破棄してください。",
                "Warning");
            return;
        }

        var name = item.Name;
        await RunBusyAsync(async client =>
        {
            if (!await client.SetActiveProfileAsync(name))
            {
                SetStatus($"プロファイル「{name}」を使用するプロファイルに設定できませんでした。", "Error");
                return;
            }

            NeedsRestart = true;
            SetStatus(
                $"次回のサービス起動から「{name}」を使用します。反映するにはサービスを再起動してください。",
                "Success");
            await TrySyncAsync(client);
        });
    }

    /// <summary>Delete a profile after asking; the prompt names the profile.</summary>
    [RelayCommand]
    private async Task DeleteProfileAsync(ProfileListItem? item)
    {
        if (item is null || IsBusy || !IsLoaded)
        {
            return;
        }

        var name = item.Name;
        var wasActive = item.IsActive;
        var wasEditing = item.IsEditing;

        var message = new StringBuilder($"プロファイル「{name}」を削除します。この操作は元に戻せません。");
        if (wasActive)
        {
            message.Append("使用中のプロファイルです。削除すると、次回のサービス起動から使うプロファイルがなくなります。");
        }

        if (wasEditing && IsDirty)
        {
            message.Append("未保存の変更も失われます。");
        }

        if (!await UserPrompt.ConfirmAsync(
                "プロファイルを削除", message.ToString(), "削除する", isDestructive: true))
        {
            return;
        }

        await RunBusyAsync(async client =>
        {
            var removed = await client.DeleteProfileAsync(name);
            if (removed && wasActive)
            {
                NeedsRestart = true;
            }

            SetStatus(
                removed
                    ? $"プロファイル「{name}」を削除しました。"
                    : $"プロファイル「{name}」は既に削除されています。",
                removed ? "Success" : "Warning");

            var summaries = await TrySyncAsync(client);
            if (wasEditing)
            {
                await LoadProfileAsync(client, PickProfileToEdit(summaries ?? []));
            }
        });
    }

    // ------------------------------------------------------------------
    // Commands: editing
    // ------------------------------------------------------------------

    /// <summary>
    /// Settings the administrator fixed with environment variables or the
    /// command line; empty when none. A profile value for them is ignored.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLockedSettings))]
    private string _lockedSettingsNotice = string.Empty;

    public bool HasLockedSettings => LockedSettingsNotice.Length > 0;

    internal static string DescribeLockedSettings(IReadOnlyList<string>? keys) =>
        keys is { Count: > 0 }
            ? $"次の設定は環境変数またはコマンドラインで固定されているため、プロファイルの値は使われません: {string.Join(", ", keys)}"
            : string.Empty;

    /// <summary>Placeholder of the shared code box: says a stored code is kept.</summary>
    public string SecurityCodePlaceholder =>
        EditSecurityCodeStored ? "設定済み（変更するときだけ入力）" : string.Empty;

    /// <summary>Drop the stored shared code on the next save.</summary>
    [RelayCommand]
    private void ForgetStoredSecurityCode() => EditSecurityCodeStored = false;

    [RelayCommand]
    private void AddPeerRow() => EditPeers.Add(new OutboundPeerRow());

    [RelayCommand]
    private void RemovePeerRow(OutboundPeerRow? row)
    {
        if (row is not null)
        {
            EditPeers.Remove(row);
        }
    }

    [RelayCommand]
    private void AddIpMappingRow() => EditIpMappings.Add(new IpMappingRow());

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
        if (!CanSave)
        {
            return;
        }

        if (!Validate())
        {
            return;
        }

        var name = EditingProfileName;
        var body = BuildBody();
        var sentSnapshot = BuildSnapshot();
        await RunBusyAsync(async client =>
        {
            // The list checked when the profile was created is empty while the
            // Service is away, and another window can add one since.
            if (IsNewProfile && (await client.ListProfilesAsync()).Any(
                p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                SetStatus(
                    $"プロファイル「{name}」は既にあるため、保存しませんでした。別の名前で作成してください。", "Error");
                return;
            }

            if (!await client.SaveProfileAsync(name, body))
            {
                SetStatus($"プロファイル「{name}」を保存できませんでした。", "Error");
                return;
            }

            // The profile exists on the Service now, whatever happens next.
            _baseline = sentSnapshot;
            IsNewProfile = false;
            IsDirty = !string.Equals(BuildSnapshot(), _baseline, StringComparison.Ordinal);

            // With no active profile the saved settings would never be
            // loaded; otherwise leave the user's choice of active profile alone.
            var state = await client.GetStateAsync();
            var active = string.IsNullOrWhiteSpace(state.ActiveProfile) ? null : state.ActiveProfile;
            var becameActive = false;
            if (active is null && await client.SetActiveProfileAsync(name))
            {
                becameActive = true;
            }

            var inUseNextStart = becameActive || string.Equals(active, name, StringComparison.Ordinal);
            if (inUseNextStart)
            {
                NeedsRestart = true;
                SetStatus(
                    $"プロファイル「{name}」を保存しました。反映するにはサービスを再起動してください。",
                    "Success");
            }
            else
            {
                SetStatus(
                    $"プロファイル「{name}」を保存しました。使用中のプロファイルではないため、動作は変わりません。",
                    "Success");
            }

            await TrySyncAsync(client);
        });
    }

    [RelayCommand]
    private async Task RestartServiceAsync()
    {
        if (IsRestarting || IsBusy)
        {
            return;
        }

        var message = IsDirty
            ? "接続中の PC との接続が数秒間切れます。未保存の変更はサービスに反映されません。"
            : "接続中の PC との接続が数秒間切れます。";
        if (!await UserPrompt.ConfirmAsync("サービスを再起動", message, "再起動する", isDestructive: true))
        {
            return;
        }

        IsRestarting = true;
        RestartProgress = string.Empty;
        try
        {
            var result = await ServiceRestart.RestartAndWaitAsync(
                new InlineProgress(text => RestartProgress = text));
            if (result.Outcome == RestartOutcome.Restarted)
            {
                NeedsRestart = false;
                SetStatus(ServiceRestart.Describe(result), "Success");
            }
            else
            {
                SetStatus(ServiceRestart.Describe(result), "Warning");
            }
        }
        catch (Exception ex)
        {
            SetStatus(FriendlyError.Describe(ex), "Error");
        }
        finally
        {
            IsRestarting = false;
            RestartProgress = string.Empty;
        }

        await RefreshCoreAsync();
    }

    // ------------------------------------------------------------------
    // Validation
    // ------------------------------------------------------------------

    /// <summary>Check every field; fills the *Error properties. True when nothing is wrong.</summary>
    private bool Validate()
    {
        _validationShown = true;

        SecurityCodeError = DescribeSecurityCodeProblem(EditSecurityCode) ?? string.Empty;

        var ports = new List<string>();
        if (!IsValidPort(EditLegacyListenPort))
        {
            ports.Add("MWB 互換の待ち受けポートは 1〜65535 の数値で入力してください。");
        }

        if (!IsValidPort(EditNativeListenPort))
        {
            ports.Add("otak-kvm (QUIC) の待ち受けポートは 1〜65535 の数値で入力してください。");
        }

        PortsError = string.Join("\n", ports);

        var hasSharedCode = !string.IsNullOrWhiteSpace(EditSecurityCode) || EditSecurityCodeStored;
        var peers = new List<string>();
        for (var i = 0; i < EditPeers.Count; i++)
        {
            var row = EditPeers[i];
            var label = $"接続先 {i + 1} 行目";
            if (string.IsNullOrWhiteSpace(row.Host))
            {
                peers.Add($"{label}: ホストを入力してください（使わない行は削除してください）。");
            }
            else if (row.Host.Trim().Any(char.IsWhiteSpace))
            {
                peers.Add($"{label}: ホストに空白は使えません。");
            }

            if (!row.TryGetPort(out _))
            {
                peers.Add($"{label}: ポートは 1〜65535 の数値で入力してください。");
            }

            var rowCodeProblem = DescribeSecurityCodeProblem(row.SecurityCode);
            if (rowCodeProblem is not null)
            {
                peers.Add($"{label}: {rowCodeProblem}");
            }
            else if (string.IsNullOrEmpty(row.SecurityCode) && !row.KeepsStoredCode && !hasSharedCode)
            {
                peers.Add(row.HasStoredCode
                    ? $"{label}: ホストかポートを変えたので、保存済みのセキュリティコードは使えません。もう一度入力してください。"
                    : $"{label}: セキュリティコードがありません。共通のセキュリティコードか、この行のコードを入力してください。");
            }
        }

        PeersError = string.Join("\n", peers);

        var mappings = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reportedDuplicates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < EditIpMappings.Count; i++)
        {
            var machine = EditIpMappings[i].MachineName.Trim();
            var address = EditIpMappings[i].IpAddress.Trim();
            if (machine.Length == 0 && address.Length == 0)
            {
                continue;   // an untouched row is simply dropped on save
            }

            if (machine.Length == 0 || address.Length == 0)
            {
                mappings.Add($"対応表 {i + 1} 行目: PC 名と IP アドレスの両方を入力してください。");
            }
            else if (!seen.Add(machine) && reportedDuplicates.Add(machine))
            {
                mappings.Add($"対応表: PC 名「{machine}」が重複しています。1 つにまとめてください。");
            }
        }

        MappingsError = string.Join("\n", mappings);

        HasValidationErrors = SecurityCodeError.Length + PortsError.Length
            + PeersError.Length + MappingsError.Length > 0;
        return !HasValidationErrors;
    }

    private void ClearValidation()
    {
        _validationShown = false;
        SecurityCodeError = string.Empty;
        PortsError = string.Empty;
        PeersError = string.Empty;
        MappingsError = string.Empty;
        HasValidationErrors = false;
    }

    /// <summary>
    /// Why <paramref name="code"/> would be refused by MWB, or <c>null</c>.
    /// Empty is fine (the MWB listener is simply off). The text never repeats the code.
    /// </summary>
    internal static string? DescribeSecurityCodeProblem(string? code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return "セキュリティコードが空白だけです。";
        }

        if (code.Any(ch => ch is < ' ' or > '~'))
        {
            return "セキュリティコードに使えるのは、半角の英数字と記号だけです。";
        }

        if (code.Length < MinSecurityCodeLength)
        {
            return $"セキュリティコードは {MinSecurityCodeLength} 文字以上で入力してください（MWB と同じ規則です）。";
        }

        return null;
    }

    internal static string? DescribeProfileNameProblem(string name)
    {
        if (name.Length is 0 or > MaxProfileNameLength
            || !name.All(ch => ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_'))
        {
            return "プロファイル名は 1〜32 文字の半角英数字、ハイフン (-)、アンダースコア (_) で入力してください。";
        }

        return null;
    }

    private static bool IsValidPort(int port) => port is >= 1 and <= 65535;

    // ------------------------------------------------------------------
    // Body / dirty tracking
    // ------------------------------------------------------------------

    private ProfileBody BuildBody()
    {
        var mappings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in EditIpMappings)
        {
            var machine = row.MachineName.Trim();
            var address = row.IpAddress.Trim();
            if (machine.Length > 0 && address.Length > 0)
            {
                mappings[machine] = address;
            }
        }

        return new ProfileBody(
            LegacySecurityCode: string.IsNullOrEmpty(EditSecurityCode) ? null : EditSecurityCode,
            LegacySecurityCodeSet: EditSecurityCodeStored,
            LegacyCompat: EditLegacyCompat,
            LegacyListenPort: EditLegacyListenPort,
            NativeListenPort: EditNativeListenPort,
            CaptureInput: EditCaptureInput,
            AdvertiseMdns: EditAdvertiseMdns,
            SelfNameOverride: string.IsNullOrWhiteSpace(EditSelfNameOverride) ? null : EditSelfNameOverride.Trim(),
            OutboundLegacyPeers: [.. EditPeers.Select(r =>
            {
                r.TryGetPort(out var port);
                return new ProfileOutboundPeer(
                    Host: r.Host.Trim(),
                    Port: port,
                    Compat: string.IsNullOrEmpty(r.Compat) ? null : r.Compat,
                    SecurityCode: string.IsNullOrEmpty(r.SecurityCode) ? null : r.SecurityCode,
                    DisplayName: string.IsNullOrWhiteSpace(r.DisplayName) ? null : r.DisplayName.Trim(),
                    SecurityCodeSet: r.KeepsStoredCode);
            })],
            IpMappings: mappings.Count > 0 ? mappings : null);
    }

    /// <summary>Everything the user can edit, as one comparable string (never logged or shown).</summary>
    private string BuildSnapshot()
    {
        var sb = new StringBuilder();
        void Add(string? value) => sb.Append(value).Append('\u001f');

        Add(EditLegacyCompat);
        Add(EditSecurityCode);
        Add(EditSecurityCodeStored ? "S" : "-");
        Add(EditSelfNameOverride);
        Add(EditLegacyListenPort.ToString(CultureInfo.InvariantCulture));
        Add(EditNativeListenPort.ToString(CultureInfo.InvariantCulture));
        Add(EditCaptureInput ? "1" : "0");
        Add(EditAdvertiseMdns ? "1" : "0");
        foreach (var r in EditPeers)
        {
            Add("P");
            Add(r.Host);
            Add(r.PortText);
            Add(r.Compat);
            Add(r.SecurityCode);
            Add(r.DisplayName);
        }

        foreach (var r in EditIpMappings)
        {
            Add("M");
            Add(r.MachineName);
            Add(r.IpAddress);
        }

        return sb.ToString();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is { } name && EditFieldNames.Contains(name))
        {
            OnEdited();
        }
    }

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (INotifyPropertyChanged row in e.OldItems)
            {
                row.PropertyChanged -= OnRowPropertyChanged;
            }
        }

        if (e.NewItems is not null)
        {
            foreach (INotifyPropertyChanged row in e.NewItems)
            {
                row.PropertyChanged += OnRowPropertyChanged;
            }
        }

        OnEdited();
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e) => OnEdited();

    private void OnEdited()
    {
        if (_suppressDirty)
        {
            return;
        }

        IsDirty = !string.Equals(BuildSnapshot(), _baseline, StringComparison.Ordinal);
        if (_validationShown)
        {
            Validate();   // keep the messages in step while the user fixes them
        }
    }

    // ------------------------------------------------------------------
    // Gates and status
    // ------------------------------------------------------------------

    partial void OnIsLoadedChanged(bool value) => UpdateGates();

    partial void OnHasProfilesChanged(bool value) => UpdateGates();

    partial void OnIsBusyChanged(bool value) => UpdateGates();

    partial void OnIsRestartingChanged(bool value) => UpdateGates();

    partial void OnConnectionErrorChanged(string value)
    {
        HasConnectionError = value.Length > 0;
        UpdateGates();
    }

    /// <summary>Recompute whether Save may run and, when it may not, the sentence that says why.</summary>
    private void UpdateGates()
    {
        ShowLoading = !IsLoaded && !HasConnectionError;
        ShowNoProfiles = IsLoaded && !HasProfiles && !HasConnectionError;
        CanRestart = !IsRestarting && !IsBusy;

        var reason = IsRestarting
            ? "サービスを再起動しています。完了するまで保存できません。"
            : IsBusy
                ? "処理中です…"
                : !IsLoaded
                    ? (HasConnectionError
                        ? "サービスに接続できないため、保存できません。"
                        : "設定を読み込み中です。")
                    : HasConnectionError
                        ? "サービスに接続できないため、保存できません。接続できるようになると有効になります。"
                        : string.Empty;
        SaveDisabledReason = reason;
        CanSave = reason.Length == 0;
    }

    private static Task<bool> ConfirmDiscardAsync(string message, string primaryText) =>
        UserPrompt.ConfirmAsync("変更を破棄", message, primaryText, isDestructive: true);

    /// <summary>One connection, one operation, one failure message; never two operations at once.</summary>
    private async Task RunBusyAsync(Func<OtakKvmServiceClient, Task> work)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await using var client = await ServiceConnection.ConnectAsync();
            await work(client);
        }
        catch (Exception ex)
        {
            SetStatus(FriendlyError.Describe(ex), "Error");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SetStatus(string text, string severity)
    {
        Status = text;
        StatusSeverity = severity;
        StatusTitle = severity switch
        {
            "Error" => "操作に失敗しました",
            "Warning" => "確認してください",
            _ => string.Empty,
        };
        StatusVisible = true;
    }

    private sealed class InlineProgress(Action<string> onReport) : IProgress<string>
    {
        public void Report(string value) => onReport(value);
    }
}

/// <summary>One profile in the list: its name, whether the Service loads it next start, whether it is being edited.</summary>
public sealed partial class ProfileListItem(string name) : ObservableObject
{
    public string Name { get; } = name;

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _detail = string.Empty;
}

/// <summary>One outbound MWB peer. The port is kept as text so a half-typed value is reported, not silently dropped.</summary>
public sealed partial class OutboundPeerRow((string Host, int Port)? storedCodeFor = null) : ObservableObject
{
    /// <summary>
    /// Host and port the Service stored a per-peer code for, or null. The
    /// Service finds a kept code by host and port, so the code is kept only
    /// while the row still names them.
    /// </summary>
    private readonly (string Host, int Port)? _storedCodeFor = storedCodeFor;

    [ObservableProperty] private string _host = string.Empty;
    [ObservableProperty] private string _portText = "15101";
    [ObservableProperty] private string _compat = string.Empty;
    [ObservableProperty] private string _securityCode = string.Empty;
    [ObservableProperty] private string _displayName = string.Empty;

    /// <summary>The Service holds a per-peer code for this row as it was loaded.</summary>
    public bool HasStoredCode => _storedCodeFor is not null;

    /// <summary>Placeholder of the row's code box.</summary>
    public string CodePlaceholder => HasStoredCode ? "設定済み" : "空欄なら共通";

    /// <summary>An empty code box keeps the stored code: the row still names the same host and port.</summary>
    internal bool KeepsStoredCode =>
        _storedCodeFor is { } stored
        && string.Equals(Host.Trim(), stored.Host, StringComparison.OrdinalIgnoreCase)
        && TryGetPort(out var port) && port == stored.Port;

    /// <summary>The port when <see cref="PortText"/> is a whole number in 1..65535.</summary>
    internal bool TryGetPort(out int port) =>
        int.TryParse(PortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port is >= 1 and <= 65535;
}

/// <summary>One manual "PC name → address" entry.</summary>
public sealed partial class IpMappingRow : ObservableObject
{
    [ObservableProperty] private string _machineName = string.Empty;
    [ObservableProperty] private string _ipAddress = string.Empty;
}
