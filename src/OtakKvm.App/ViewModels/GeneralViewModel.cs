using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

public sealed partial class GeneralViewModel : ObservableObject, IAutoRefreshable
{
    private static readonly SolidColorBrush BrushOnline =
        Freeze(new SolidColorBrush(Color.FromRgb(0x5A, 0xC8, 0x6A)));   // green
    private static readonly SolidColorBrush BrushOffline =
        Freeze(new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80)));   // gray
    private static readonly SolidColorBrush BrushWarning =
        Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xB6, 0x3C)));   // amber
    private static readonly SolidColorBrush BrushCritical =
        Freeze(new SolidColorBrush(Color.FromRgb(0xE8, 0x4A, 0x4A)));   // red

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    private readonly PollingDriver _driver;

    [ObservableProperty] private string _selfName = "(未取得)";
    [ObservableProperty] private string _selfIdHex = "0x????????";

    [ObservableProperty] private string _statusLine = "Service に接続確認中…";
    [ObservableProperty] private Brush _statusBrush = BrushOffline;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isBusy;

    [ObservableProperty] private string _nativeEndpoint = "(未取得)";
    [ObservableProperty] private Brush _nativeBrush = BrushOffline;

    [ObservableProperty] private string _legacyEndpoint = "(未取得)";
    [ObservableProperty] private string _legacyCompat = "Garage";
    [ObservableProperty] private string _legacySecurityStatus = "未設定";
    [ObservableProperty] private Brush _legacyBrush = BrushOffline;

    [ObservableProperty] private string _mdnsInstance = "(未取得)";
    [ObservableProperty] private Brush _mdnsBrush = BrushOffline;

    [ObservableProperty] private bool _captureEnabled;
    [ObservableProperty] private string _captureText = "未取得";
    [ObservableProperty] private Brush _captureBrush = BrushOffline;

    [ObservableProperty] private string _activeProfileText = "(appsettings のみ)";

    [ObservableProperty] private string _restartStatus = string.Empty;
    [ObservableProperty] private bool _hasRestartInfo;

    [ObservableProperty] private string _lastUpdatedText = string.Empty;

    [ObservableProperty] private bool _noPeersVisible = true;

    public ObservableCollection<PeerStatusRow> Peers { get; } = [];

    public GeneralViewModel()
    {
        _driver = new PollingDriver(TimeSpan.FromSeconds(2), RefreshAsync);
    }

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
            await using var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2));
            var status = await client.GetStateAsync();
            ApplyStatus(status);
            IsConnected = true;
            StatusBrush = BrushOnline;
            StatusLine = $"Service 稼働中 — {status.Peers.Count} ピア";
            LastUpdatedText = $"最終更新: {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            IsConnected = false;
            StatusBrush = BrushCritical;
            StatusLine = $"Service に接続できません ({ex.GetType().Name})";
            LastUpdatedText = $"最終更新: {DateTime.Now:HH:mm:ss} (失敗)";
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
        SelfIdHex = $"0x{status.SelfId:X8}";

        if (status.NativeEndpoint is null)
        {
            NativeEndpoint = "無効 (listen しない)";
            NativeBrush = BrushOffline;
        }
        else
        {
            NativeEndpoint = status.NativeEndpoint;
            NativeBrush = BrushOnline;
        }

        LegacyCompat = status.LegacyCompat;
        if (status.LegacyEndpoint is null)
        {
            LegacyEndpoint = "無効 (listen しない)";
            LegacyBrush = BrushOffline;
        }
        else if (!status.LegacySecurityCodeConfigured)
        {
            LegacyEndpoint = status.LegacyEndpoint;
            LegacyBrush = BrushWarning;
        }
        else
        {
            LegacyEndpoint = status.LegacyEndpoint;
            LegacyBrush = BrushOnline;
        }

        LegacySecurityStatus = status.LegacySecurityCodeConfigured
            ? "設定済"
            : "未設定 (MWB listener 停止中)";

        if (status.MdnsInstance is null)
        {
            MdnsInstance = "無効";
            MdnsBrush = BrushOffline;
        }
        else
        {
            MdnsInstance = status.MdnsInstance;
            MdnsBrush = BrushOnline;
        }

        CaptureEnabled = status.CaptureEnabled;
        CaptureText = status.CaptureEnabled ? "有効" : "無効";
        CaptureBrush = status.CaptureEnabled ? BrushOnline : BrushOffline;

        ActiveProfileText = status.ActiveProfile ?? "(appsettings のみ)";

        // Reconcile peer list in place so existing rows preserve identity.
        var incoming = status.Peers.ToDictionary(p => p.Id);
        for (var i = Peers.Count - 1; i >= 0; i--)
        {
            if (!incoming.ContainsKey(Peers[i].Id))
            {
                Peers.RemoveAt(i);
            }
        }

        foreach (var p in status.Peers)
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

        NoPeersVisible = Peers.Count == 0;
    }

    private void ResetFields()
    {
        NativeEndpoint = "(接続失敗)";
        LegacyEndpoint = "(接続失敗)";
        MdnsInstance = "(接続失敗)";
        CaptureText = "(接続失敗)";
        ActiveProfileText = "(接続失敗)";
        NativeBrush = BrushCritical;
        LegacyBrush = BrushCritical;
        MdnsBrush = BrushCritical;
        CaptureBrush = BrushCritical;
        Peers.Clear();
    }

    [RelayCommand]
    private async Task RestartServiceAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        HasRestartInfo = true;
        RestartStatus = "Service に再起動リクエストを送信中…";
        try
        {
            await using (var client = await OtakKvmServiceClient.ConnectAsync(
                connectTimeout: TimeSpan.FromSeconds(2)))
            {
                await client.RestartServiceAsync();
            }

            RestartStatus = "再起動を要求しました。復帰を待機中…";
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
                        return;
                    }
                }
                catch
                {
                    // still down
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500));
            }

            RestartStatus = $"タイムアウト ({timeout.TotalSeconds:F0}s)。Service が自動復帰しない場合は手動で起動してください。";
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
}

public sealed partial class PeerStatusRow : ObservableObject
{
    public uint Id { get; init; }

    [ObservableProperty] private string _idHex = string.Empty;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _kind = string.Empty;
    [ObservableProperty] private string _state = string.Empty;
    [ObservableProperty] private Brush _stateBrush =
        new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));

    public static PeerStatusRow From(PeerSnapshot p)
    {
        var row = new PeerStatusRow { Id = p.Id, IdHex = $"0x{p.Id:X8}" };
        row.Update(p);
        return row;
    }

    public void Update(PeerSnapshot p)
    {
        Name = p.Name;
        Kind = p.Kind;
        State = p.State;
        StateBrush = p.State.Equals("Ready", StringComparison.OrdinalIgnoreCase)
            || p.State.Equals("Running", StringComparison.OrdinalIgnoreCase)
            || p.State.Equals("Connected", StringComparison.OrdinalIgnoreCase)
                ? new SolidColorBrush(Color.FromRgb(0x5A, 0xC8, 0x6A))
                : p.State.Equals("Handshaking", StringComparison.OrdinalIgnoreCase)
                    || p.State.Equals("Connecting", StringComparison.OrdinalIgnoreCase)
                    ? new SolidColorBrush(Color.FromRgb(0xF2, 0xB6, 0x3C))
                    : new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));
        StateBrush.Freeze();
    }
}
