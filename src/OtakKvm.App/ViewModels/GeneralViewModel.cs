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
            await using (var client = await ServiceConnection.ConnectAsync())
            {
                status = await client.GetStateAsync();
            }

            ApplyStatus(status);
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
