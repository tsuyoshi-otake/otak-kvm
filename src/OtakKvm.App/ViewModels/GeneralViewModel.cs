using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

public sealed partial class GeneralViewModel : ObservableObject, IAutoRefreshable
{
    private const string NotListening = "無効（待ち受けしていません）";
    private const string Unknown = "—";

    private readonly PollingDriver _driver;

    [ObservableProperty] private string _selfName = "読み込み中…";
    [ObservableProperty] private string _selfIdHex = string.Empty;

    [ObservableProperty] private string _statusLine = "サービスに接続しています…";
    [ObservableProperty] private Brush _statusBrush = PeerStatePresentation.NeutralBrush;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isBusy;

    [ObservableProperty] private string _nativeEndpoint = Unknown;
    [ObservableProperty] private Brush _nativeBrush = PeerStatePresentation.NeutralBrush;

    [ObservableProperty] private string _legacyEndpoint = Unknown;
    [ObservableProperty] private string _legacyCompat = Unknown;
    [ObservableProperty] private string _legacySecurityStatus = Unknown;
    [ObservableProperty] private Brush _legacyBrush = PeerStatePresentation.NeutralBrush;

    [ObservableProperty] private string _mdnsInstance = Unknown;
    [ObservableProperty] private Brush _mdnsBrush = PeerStatePresentation.NeutralBrush;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCaptureOffWarning))]
    private bool _captureEnabled;

    [ObservableProperty] private string _captureText = Unknown;
    [ObservableProperty] private Brush _captureBrush = PeerStatePresentation.NeutralBrush;

    [ObservableProperty] private string _activeProfileText = Unknown;

    [ObservableProperty] private string _restartStatus = string.Empty;
    [ObservableProperty] private bool _hasRestartInfo;

    [ObservableProperty] private string _lastUpdatedText = string.Empty;

    [ObservableProperty] private bool _noPeersVisible = true;
    [ObservableProperty] private bool _hasPeers;

    /// <summary>
    /// The Easy Mouse mode name the selector shows (#48); null while the
    /// Service is not reachable, predates the setting or reports a mode this
    /// App does not know. Picking a choice sends it to the Service at once.
    /// </summary>
    [ObservableProperty] private string? _selectedEasyMouseMode;

    /// <summary>The selector can be used: the Service reports a known mode and nothing fixes it.</summary>
    [ObservableProperty] private bool _isEasyMouseEditable;

    /// <summary>Why the selector cannot be used, or what the last change did; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEasyMouseNote))]
    private string _easyMouseNote = string.Empty;

    public bool HasEasyMouseNote => EasyMouseNote.Length > 0;

    public IReadOnlyList<EasyMouseModeOption> EasyMouseOptions => EasyMouseModePresentation.Options;

    // Set while a polled state is copied in, so that copy is not sent back.
    private bool _applyingStatus;

    // Bumped when a change is sent. A poll that began before it carries the
    // mode from before the change and must not put it back in the selector.
    private int _easyMouseGeneration;
    private int _easyMouseWritesInFlight;

    // The mode EasyMouseNote is about; the note goes once another mode shows.
    private string? _easyMouseNoteMode;

    /// <summary>The last change sent from the selector. For tests.</summary>
    internal Task EasyMouseChange { get; private set; } = Task.CompletedTask;

    public ObservableCollection<PeerStatusRow> Peers { get; } = [];

    /// <summary>
    /// The Service answers but does not capture this PC's input, so the
    /// mouse can never leave this screen — the most common "it does
    /// nothing" cause, worth a warning rather than a grey "無効".
    /// </summary>
    public bool ShowCaptureOffWarning => IsConnected && !CaptureEnabled;

    public GeneralViewModel()
    {
        _driver = new PollingDriver(TimeSpan.FromSeconds(2), RefreshAsync);
    }

    partial void OnIsConnectedChanged(bool value) => OnPropertyChanged(nameof(ShowCaptureOffWarning));

    public void StartAutoRefresh() => _driver.Start();

    public void StopAutoRefresh() => _driver.Stop();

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
            ServiceStatusSnapshot status;
            var easyMouseGeneration = _easyMouseGeneration;
            await using (var client = await ServiceConnection.ConnectAsync())
            {
                status = await client.GetStateAsync();
            }

            ApplyStatus(status);
            if (easyMouseGeneration == _easyMouseGeneration && _easyMouseWritesInFlight == 0)
            {
                ApplyEasyMouse(status);
            }

            IsConnected = true;
            var linkUp = status.Peers.Count(p => PeerStatePresentation.IsLinkUp(p.State));
            StatusBrush = PeerStatePresentation.OkBrush;
            StatusLine = linkUp > 0
                ? $"サービス稼働中 — {linkUp} 台の PC と接続中"
                : "サービス稼働中 — 接続している PC はありません";
            LastUpdatedText = $"最終更新 {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            IsConnected = false;
            StatusBrush = PeerStatePresentation.ErrorBrush;
            StatusLine = FriendlyError.Describe(ex);
            LastUpdatedText = $"最終確認 {DateTime.Now:HH:mm:ss}（失敗）";
            ResetFields();
            ShowEasyMouse(null, editable: false, note: string.Empty);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyStatus(ServiceStatusSnapshot status)
    {
        SelfName = status.SelfName;
        SelfIdHex = $"ID 0x{status.SelfId:X8}";

        if (status.NativeEndpoint is null)
        {
            NativeEndpoint = NotListening;
            NativeBrush = PeerStatePresentation.NeutralBrush;
        }
        else
        {
            NativeEndpoint = $"UDP {status.NativeEndpoint}";
            NativeBrush = PeerStatePresentation.OkBrush;
        }

        LegacyCompat = $"互換: {LegacyCompatPresentation.Label(status.LegacyCompat)}";
        if (!status.LegacySecurityCodeConfigured)
        {
            // The MWB listener refuses to run without a security code.
            LegacyEndpoint = status.LegacyEndpoint is null
                ? "停止中（セキュリティ コード未設定）"
                : $"TCP {status.LegacyEndpoint}";
            LegacyBrush = PeerStatePresentation.WarningBrush;
        }
        else if (status.LegacyEndpoint is null)
        {
            LegacyEndpoint = NotListening;
            LegacyBrush = PeerStatePresentation.NeutralBrush;
        }
        else
        {
            LegacyEndpoint = $"TCP {status.LegacyEndpoint}";
            LegacyBrush = PeerStatePresentation.OkBrush;
        }

        LegacySecurityStatus = status.LegacySecurityCodeConfigured
            ? "セキュリティ コード: 設定済み"
            : "セキュリティ コード: 未設定（「設定」ページで入力できます）";

        if (status.MdnsInstance is null)
        {
            MdnsInstance = "無効";
            MdnsBrush = PeerStatePresentation.NeutralBrush;
        }
        else
        {
            MdnsInstance = status.MdnsInstance;
            MdnsBrush = PeerStatePresentation.OkBrush;
        }

        CaptureEnabled = status.CaptureEnabled;
        CaptureText = status.CaptureEnabled ? "オン" : "オフ";
        CaptureBrush = status.CaptureEnabled
            ? PeerStatePresentation.OkBrush
            : PeerStatePresentation.WarningBrush;

        ActiveProfileText = string.IsNullOrEmpty(status.ActiveProfile)
            ? "プロファイル: なし（既定の設定）"
            : $"プロファイル: {status.ActiveProfile}";

        // Reconcile peer list in place so existing rows preserve identity.
        // One PC can be listed on both transports; show it once.
        var incoming = status.Peers.DistinctBy(p => p.Id).ToList();
        var ids = incoming.Select(p => p.Id).ToHashSet();
        for (var i = Peers.Count - 1; i >= 0; i--)
        {
            if (!ids.Contains(Peers[i].Id))
            {
                Peers.RemoveAt(i);
            }
        }

        foreach (var p in incoming)
        {
            var existing = Peers.FirstOrDefault(r => r.Id == p.Id);
            if (existing is null)
            {
                Peers.Add(PeerStatusRow.From(p));
            }
            else
            {
                existing.Update(p);
            }
        }

        HasPeers = Peers.Count > 0;
        NoPeersVisible = !HasPeers;
    }

    private void ResetFields()
    {
        // The Service owns the reported name and ID; without it, show the
        // Windows computer name and no ID rather than "loading…" or a stale ID.
        SelfName = Environment.MachineName;
        SelfIdHex = string.Empty;
        NativeEndpoint = Unknown;
        LegacyEndpoint = Unknown;
        LegacyCompat = Unknown;
        LegacySecurityStatus = Unknown;
        MdnsInstance = Unknown;
        CaptureText = Unknown;
        ActiveProfileText = Unknown;
        NativeBrush = PeerStatePresentation.NeutralBrush;
        LegacyBrush = PeerStatePresentation.NeutralBrush;
        MdnsBrush = PeerStatePresentation.NeutralBrush;
        CaptureBrush = PeerStatePresentation.NeutralBrush;
        Peers.Clear();
        HasPeers = false;
        NoPeersVisible = false;
    }

    private void ApplyEasyMouse(ServiceStatusSnapshot status)
    {
        var locked = status.LockedSettings?.Contains("EasyMouseMode", StringComparer.OrdinalIgnoreCase) == true;
        var option = EasyMouseModePresentation.Find(status.EasyMouseMode);
        if (option is null || locked)
        {
            _easyMouseNoteMode = null;
        }

        if (status.EasyMouseMode is null)
        {
            ShowEasyMouse(null, editable: false, "このバージョンのサービスでは変更できません。サービスを更新してください。");
        }
        else if (option is null)
        {
            ShowEasyMouse(null, editable: false, $"サービスのモード「{status.EasyMouseMode}」はこのアプリでは選べません。アプリを更新してください。");
        }
        else if (locked)
        {
            ShowEasyMouse(option.Value, editable: false, "環境変数またはコマンドラインで固定されているため変更できません。");
        }
        else
        {
            // The note of the last change stays until the mode changes
            // another way (the hotkey, another App window).
            var keepNote = string.Equals(_easyMouseNoteMode, option.Value, StringComparison.OrdinalIgnoreCase);
            ShowEasyMouse(option.Value, editable: true, keepNote ? EasyMouseNote : string.Empty);
        }
    }

    private void ShowEasyMouse(string? mode, bool editable, string note)
    {
        _applyingStatus = true;
        try
        {
            SelectedEasyMouseMode = mode;
        }
        finally
        {
            _applyingStatus = false;
        }

        IsEasyMouseEditable = editable;
        EasyMouseNote = note;
    }

    partial void OnSelectedEasyMouseModeChanged(string? oldValue, string? newValue)
    {
        if (_applyingStatus || newValue is null || !IsEasyMouseEditable)
        {
            return;
        }

        EasyMouseChange = SendEasyMouseModeAsync(newValue, oldValue);
    }

    private async Task SendEasyMouseModeAsync(string mode, string? previous)
    {
        _easyMouseGeneration++;
        _easyMouseWritesInFlight++;
        var label = EasyMouseModePresentation.Find(mode)?.Label ?? mode;
        try
        {
            bool applied;
            await using (var client = await ServiceConnection.ConnectAsync())
            {
                applied = await client.SetEasyMouseModeAsync(mode);
            }

            // A refusal means the Service's mode did not change; the next
            // poll puts its mode (and the lock, if that is why) back.
            _easyMouseNoteMode = applied ? mode : previous;
            EasyMouseNote = applied
                ? $"「{label}」にしました。すぐに反映され、再起動後もこの設定です。"
                : "サービスが変更を受け付けませんでした。";
        }
        catch (Exception ex)
        {
            _easyMouseNoteMode = previous;
            EasyMouseNote = FriendlyError.Describe(ex);
        }
        finally
        {
            _easyMouseWritesInFlight--;
        }
    }

    [RelayCommand]
    private async Task RestartServiceAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var confirmed = await UserPrompt.ConfirmAsync(
            "サービスを再起動",
            "接続中の PC との接続が数秒間切れます。",
            "再起動する");
        if (!confirmed)
        {
            return;
        }

        IsBusy = true;
        HasRestartInfo = true;
        try
        {
            var result = await ServiceRestart.RestartAndWaitAsync(
                new Progress<string>(text => RestartStatus = text));
            RestartStatus = ServiceRestart.Describe(result);
        }
        catch (Exception ex)
        {
            RestartStatus = FriendlyError.Describe(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed partial class PeerStatusRow : ObservableObject
{
    public uint Id { get; init; }

    [ObservableProperty] private string _idHex = string.Empty;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _kind = string.Empty;
    [ObservableProperty] private string _state = string.Empty;
    [ObservableProperty] private Brush _stateBrush = PeerStatePresentation.NeutralBrush;

    public static PeerStatusRow From(PeerSnapshot p)
    {
        var row = new PeerStatusRow { Id = p.Id, IdHex = $"0x{p.Id:X8}" };
        row.Update(p);
        return row;
    }

    public void Update(PeerSnapshot p)
    {
        var (label, severity) = PeerStatePresentation.Describe(p.State);
        Name = string.IsNullOrWhiteSpace(p.Name) ? "名前のない PC" : p.Name;
        Kind = PeerStatePresentation.KindLabel(p.Kind);
        State = label;
        StateBrush = PeerStatePresentation.BrushFor(severity);
    }
}
