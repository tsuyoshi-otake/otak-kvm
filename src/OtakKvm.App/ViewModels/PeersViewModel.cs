using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OtakKvm.Ipc;
using InfoBarSeverity = Wpf.Ui.Controls.InfoBarSeverity;

namespace OtakKvm.App.ViewModels;

/// <summary>
/// One message the page shows in an InfoBar (result of the last invite,
/// join, remove or file transfer). <see cref="IsOpen"/> is two-way bound so
/// the user can dismiss it.
/// </summary>
public sealed partial class PageNotice : ObservableObject
{
    [ObservableProperty] private string _text = string.Empty;
    [ObservableProperty] private InfoBarSeverity _severity = InfoBarSeverity.Informational;
    [ObservableProperty] private bool _isOpen;

    public void Show(string text, InfoBarSeverity severity)
    {
        Text = text;
        Severity = severity;
        IsOpen = true;
    }

    public void Clear()
    {
        Text = string.Empty;
        IsOpen = false;
    }
}

/// <summary>
/// The pairing page: invite another PC (mint a PIN), join another PC with
/// its PIN, list attached and paired PCs, and send files over the MWB
/// clipboard channel. All Service access goes through
/// <see cref="ServiceConnection"/>; every failure reaches the user as a
/// <see cref="FriendlyError"/> sentence.
/// </summary>
public sealed partial class PeersViewModel : ObservableObject, IAutoRefreshable
{
    public const string InviteExpiredMessage =
        "PIN の有効期限が切れました。もう一度発行してください。";

    internal const int DefaultNativePort = 15201;
    internal const int DefaultLegacyPort = 15101;

    private const string FileDropIdleText = "ここへファイルをドロップして送信";

    private static readonly TimeSpan NameResolutionTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CopyStatusLifetime = TimeSpan.FromSeconds(3);

    private readonly TimeProvider _time;
    private readonly PollingDriver _refreshDriver;
    private readonly PollingDriver _clockDriver;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    private DateTimeOffset? _inviteExpiresUtc;
    private DateTimeOffset? _copyStatusClearAt;

    // ---- This PC ----
    [ObservableProperty] private string _selfName = Environment.MachineName;
    [ObservableProperty] private string _nativePortText = DescribeNativeListen($"0.0.0.0:{DefaultNativePort}");
    [ObservableProperty] private string _legacyPortText = DescribeLegacyListen($"0.0.0.0:{DefaultLegacyPort}");
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLanAddressNote))]
    private string _lanAddressNote = string.Empty;
    [ObservableProperty] private string _copyStatus = string.Empty;

    // ---- Invite ----
    [ObservableProperty] private string _invitePin = string.Empty;
    [ObservableProperty] private string _inviteExpiry = string.Empty;
    [ObservableProperty] private bool _hasInvite;
    [ObservableProperty] private bool _pinExpired;
    [ObservableProperty] private bool _isInviting;

    // ---- Join ----
    [ObservableProperty] private string _joinHost = string.Empty;
    [ObservableProperty] private string _joinPort = DefaultNativePort.ToString(CultureInfo.InvariantCulture);
    [ObservableProperty] private string _joinPin = string.Empty;
    [ObservableProperty] private bool _isJoining;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasJoinHostError))]
    private string _joinHostError = string.Empty;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasJoinPortError))]
    private string _joinPortError = string.Empty;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasJoinPinError))]
    private string _joinPinError = string.Empty;

    // ---- Lists / refresh ----
    [ObservableProperty] private int _pairedCount;
    [ObservableProperty] private bool _hasData;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRefreshError))]
    private string _refreshError = string.Empty;

    [ObservableProperty] private string _refreshErrorTitle = string.Empty;

    // ---- File transfer ----
    [ObservableProperty] private string _fileTargetHost = string.Empty;
    [ObservableProperty] private string _fileDropStatus = FileDropIdleText;
    [ObservableProperty] private bool _isUploading;

    public PeersViewModel() : this(TimeProvider.System)
    {
    }

    internal PeersViewModel(TimeProvider time)
    {
        _time = time;
        _refreshDriver = new PollingDriver(TimeSpan.FromSeconds(3), PollAsync);
        _clockDriver = new PollingDriver(TimeSpan.FromSeconds(1), OnSecondTickAsync);
    }

    public ObservableCollection<ConnectedPeerRow> ConnectedPeers { get; } = [];

    public ObservableCollection<PairedPeerRow> PairedPeers { get; } = [];

    /// <summary>LAN IPv4 addresses of this PC; the other PC types one of them to join.</summary>
    public ObservableCollection<string> LanAddresses { get; } = [];

    public PageNotice InviteNotice { get; } = new();

    public PageNotice JoinNotice { get; } = new();

    public PageNotice PairedNotice { get; } = new();

    public PageNotice FileNotice { get; } = new();

    public bool HasLanAddressNote => LanAddressNote.Length > 0;

    public bool HasRefreshError => RefreshError.Length > 0;

    public bool HasJoinHostError => JoinHostError.Length > 0;

    public bool HasJoinPortError => JoinPortError.Length > 0;

    public bool HasJoinPinError => JoinPinError.Length > 0;

    /// <summary>True only after a successful refresh: an empty list is then a fact, not "not loaded yet".</summary>
    public bool ShowNoConnected => HasData && !HasRefreshError && ConnectedPeers.Count == 0;

    public bool ShowNoPaired => HasData && !HasRefreshError && PairedPeers.Count == 0;

    /// <summary>Test seam: name lookup used for non-literal hosts.</summary>
    internal Func<string, CancellationToken, Task<IPAddress[]>> HostResolver { get; set; } =
        static (host, ct) => Dns.GetHostAddressesAsync(host, ct);

    public void StartAutoRefresh()
    {
        _refreshDriver.Start();
        _clockDriver.Start();
    }

    public void StopAutoRefresh()
    {
        _refreshDriver.Stop();
        _clockDriver.Stop();
    }

    partial void OnJoinHostChanged(string value) => JoinHostError = string.Empty;

    partial void OnJoinPortChanged(string value) => JoinPortError = string.Empty;

    partial void OnJoinPinChanged(string value) => JoinPinError = string.Empty;

    // ------------------------------------------------------------------
    // Refresh
    // ------------------------------------------------------------------

    /// <summary>Background tick: skipped when a refresh is already running.</summary>
    private async Task PollAsync()
    {
        if (!await _refreshGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            await RefreshCoreAsync();
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>User-requested refresh: waits for a running one, then reads again.</summary>
    private async Task RefreshNowAsync()
    {
        await _refreshGate.WaitAsync();
        try
        {
            await RefreshCoreAsync();
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task RefreshCoreAsync()
    {
        await RefreshLanAddressesAsync();

        try
        {
            await using var client = await ServiceConnection.ConnectAsync();
            var paired = await client.ListPairedPeersAsync();
            var state = await client.GetStateAsync();
            ApplySnapshot(paired, state);
        }
        catch (Exception ex)
        {
            ApplyRefreshFailure(ex);
        }
    }

    private async Task RefreshLanAddressesAsync()
    {
        var found = await Task.Run(LocalAddressFinder.FindLanIPv4);
        if (!LanAddresses.SequenceEqual(found))
        {
            LanAddresses.Clear();
            foreach (var address in found)
            {
                LanAddresses.Add(address);
            }
        }

        LanAddressNote = found.Count == 0
            ? "この PC の IPv4 アドレスが見つかりません。ネットワークに接続してください。"
            : string.Empty;
    }

    private void ApplySnapshot(IReadOnlyList<PairedPeerSnapshot> paired, ServiceStatusSnapshot state)
    {
        RefreshError = string.Empty;
        RefreshErrorTitle = string.Empty;

        if (!string.IsNullOrWhiteSpace(state.SelfName))
        {
            SelfName = state.SelfName;
        }

        NativePortText = DescribeNativeListen(state.NativeEndpoint);
        LegacyPortText = DescribeLegacyListen(state.LegacyEndpoint);

        SyncConnected(state.Peers);
        SyncPaired(paired, state.Peers);

        HasData = true;
        NotifyListState();
    }

    private void SyncConnected(IReadOnlyList<PeerSnapshot> peers)
    {
        for (var i = ConnectedPeers.Count - 1; i >= 0; i--)
        {
            var row = ConnectedPeers[i];
            if (!peers.Any(p => p.Id == row.Id && p.Kind == row.Kind))
            {
                ConnectedPeers.RemoveAt(i);
            }
        }

        foreach (var p in peers)
        {
            var row = ConnectedPeers.FirstOrDefault(r => r.Id == p.Id && r.Kind == p.Kind);
            if (row is null)
            {
                ConnectedPeers.Add(ConnectedPeerRow.From(p));
            }
            else
            {
                row.Update(p);
            }
        }
    }

    private void SyncPaired(IReadOnlyList<PairedPeerSnapshot> paired, IReadOnlyList<PeerSnapshot> peers)
    {
        // A PC can be attached over both transports; show the best link state.
        var runtimeById = peers
            .GroupBy(p => p.Id)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(p => PeerStatePresentation.IsLinkUp(p.State)).First());

        var incoming = paired.Select(p => p.FingerprintHex).ToHashSet();
        for (var i = PairedPeers.Count - 1; i >= 0; i--)
        {
            if (!incoming.Contains(PairedPeers[i].FingerprintHex))
            {
                PairedPeers.RemoveAt(i);
            }
        }

        foreach (var p in paired)
        {
            runtimeById.TryGetValue(p.Id, out var runtime);
            var row = PairedPeers.FirstOrDefault(r => r.FingerprintHex == p.FingerprintHex);
            if (row is null)
            {
                PairedPeers.Add(PairedPeerRow.From(p, runtime));
            }
            else
            {
                row.Update(p, runtime);
            }
        }

        PairedCount = PairedPeers.Count;
    }

    /// <summary>
    /// The Service could not be read: nothing on the page may keep claiming a
    /// live state. Attached PCs are dropped; paired PCs (stored data) stay
    /// but their state becomes "不明".
    /// </summary>
    private void ApplyRefreshFailure(Exception ex)
    {
        // The title names what failed; the message (FriendlyError) says why.
        RefreshErrorTitle = "ペアリング情報を読み込めません";
        RefreshError = FriendlyError.Describe(ex);

        ConnectedPeers.Clear();
        foreach (var row in PairedPeers)
        {
            row.MarkUnknown();
        }

        NotifyListState();
    }

    private void NotifyListState()
    {
        OnPropertyChanged(nameof(ShowNoConnected));
        OnPropertyChanged(nameof(ShowNoPaired));
    }

    [RelayCommand]
    private Task RefreshPeersAsync() => RefreshNowAsync();

    // ------------------------------------------------------------------
    // This PC's addresses
    // ------------------------------------------------------------------

    [RelayCommand]
    private void CopyAddress(string? address)
    {
        // Clipboard needs the WPF UI thread; there is none in unit tests.
        if (string.IsNullOrWhiteSpace(address) || Application.Current is null)
        {
            return;
        }

        try
        {
            Clipboard.SetText(address);
            ShowCopyStatus($"{address} をコピーしました。");
        }
        catch (ExternalException)
        {
            ShowCopyStatus("クリップボードにコピーできませんでした。もう一度お試しください。");
        }
    }

    private void ShowCopyStatus(string text)
    {
        CopyStatus = text;
        _copyStatusClearAt = _time.GetUtcNow() + CopyStatusLifetime;
    }

    internal static string DescribeNativeListen(string? endpoint) => endpoint is null
        ? "otak-kvm (QUIC): 無効（待ち受けなし）"
        : $"otak-kvm (QUIC): UDP {ParsePort(endpoint) ?? DefaultNativePort}";

    internal static string DescribeLegacyListen(string? endpoint) => endpoint is null
        ? "MWB 互換: 無効（待ち受けなし）"
        : $"MWB 互換: TCP {ParsePort(endpoint) ?? DefaultLegacyPort}";

    /// <summary>Port of an endpoint string such as "0.0.0.0:15201" or "[::]:15201".</summary>
    internal static int? ParsePort(string? endpoint) =>
        IPEndPoint.TryParse(endpoint ?? string.Empty, out var ep) ? ep.Port : null;

    // ------------------------------------------------------------------
    // Invite
    // ------------------------------------------------------------------

    private Task OnSecondTickAsync()
    {
        UpdateInviteCountdown();

        if (_copyStatusClearAt is { } clearAt && _time.GetUtcNow() >= clearAt)
        {
            CopyStatus = string.Empty;
            _copyStatusClearAt = null;
        }

        return Task.CompletedTask;
    }

    /// <summary>Updates the "残り m:ss" text, or hides the PIN once it expired.</summary>
    internal void UpdateInviteCountdown()
    {
        if (!HasInvite || _inviteExpiresUtc is not { } expiresUtc)
        {
            return;
        }

        var remaining = expiresUtc - _time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            ClearInvite();
            PinExpired = true;
            return;
        }

        var seconds = (int)Math.Ceiling(remaining.TotalSeconds);
        InviteExpiry = $"有効期限 残り {seconds / 60}:{seconds % 60:D2}";
    }

    private void ClearInvite()
    {
        InvitePin = string.Empty;
        InviteExpiry = string.Empty;
        HasInvite = false;
        PinExpired = false;
        _inviteExpiresUtc = null;
    }

    [RelayCommand]
    private async Task BeginInviteAsync()
    {
        IsInviting = true;
        InviteNotice.Clear();
        try
        {
            await using var client = await ServiceConnection.ConnectAsync();
            var invitation = await client.BeginInviteAsync(SelfName);
            InvitePin = invitation.Pin;
            _inviteExpiresUtc = invitation.ExpiresAtUtc;
            HasInvite = true;
            PinExpired = false;
            UpdateInviteCountdown();
        }
        catch (Exception ex)
        {
            InviteNotice.Show(FriendlyError.Describe(ex), InfoBarSeverity.Error);
        }
        finally
        {
            IsInviting = false;
        }
    }

    [RelayCommand]
    private async Task CancelInviteAsync()
    {
        var pin = InvitePin;
        if (!HasInvite || pin.Length == 0)
        {
            return;
        }

        try
        {
            await using var client = await ServiceConnection.ConnectAsync();
            await client.CancelInviteAsync(pin);
        }
        catch (Exception ex)
        {
            // The PIN may still be valid on the Service, so keep showing it.
            InviteNotice.Show(FriendlyError.Describe(ex), InfoBarSeverity.Error);
            return;
        }

        ClearInvite();
        InviteNotice.Show("PIN を取り消しました。", InfoBarSeverity.Informational);
    }

    // ------------------------------------------------------------------
    // Join
    // ------------------------------------------------------------------

    [RelayCommand]
    private async Task JoinAsync()
    {
        if (!TryValidateJoin(out var host, out var port, out var pin))
        {
            JoinNotice.Clear();
            return;
        }

        IsJoining = true;
        JoinNotice.Show("接続しています…", InfoBarSeverity.Informational);
        try
        {
            var address = await ResolveHostAsync(host);
            if (address is null)
            {
                JoinHostError = $"「{host}」の名前を解決できませんでした。IP アドレスを入力してください。";
                JoinNotice.Clear();
                return;
            }

            await using var client = await ServiceConnection.ConnectAsync();
            var result = await client.JoinPeerAsync(address.ToString(), port, pin, SelfName);
            if (result.Paired)
            {
                var remote = string.IsNullOrWhiteSpace(result.RemoteName) ? "相手の PC" : result.RemoteName;
                JoinPin = string.Empty;
                JoinNotice.Show($"{remote} とペアリングしました。", InfoBarSeverity.Success);
                await RefreshNowAsync();
            }
            else
            {
                JoinNotice.Show(FriendlyError.DescribeJoinFailure(result.Reason), InfoBarSeverity.Error);
            }
        }
        catch (Exception ex)
        {
            JoinNotice.Show(FriendlyError.Describe(ex), InfoBarSeverity.Error);
        }
        finally
        {
            IsJoining = false;
        }
    }

    /// <summary>Checks the form before any IPC; fills the per-field error texts.</summary>
    private bool TryValidateJoin(out string host, out int port, out string pin)
    {
        host = (JoinHost ?? string.Empty).Trim();
        pin = (JoinPin ?? string.Empty).Trim();
        var portText = (JoinPort ?? string.Empty).Trim();

        JoinHostError = ValidateHost(host);

        port = 0;
        JoinPortError = int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port is >= 1 and <= 65535
            ? string.Empty
            : "ポートは 1〜65535 の半角数字で入力してください。";

        JoinPinError = pin.Length == 0
            ? "PIN を入力してください。相手の PC に表示されている 6 桁の数字です。"
            : pin.Length == 6 && pin.All(char.IsAsciiDigit)
                ? string.Empty
                : "PIN は半角の数字 6 桁で入力してください。";

        return !HasJoinHostError && !HasJoinPortError && !HasJoinPinError;
    }

    private static string ValidateHost(string host)
    {
        if (host.Length == 0)
        {
            return "相手の PC のアドレスを入力してください。";
        }

        if (TryParseIpLiteral(host, out _))
        {
            return string.Empty;
        }

        if (host.All(c => char.IsAsciiDigit(c) || c == '.'))
        {
            return "IP アドレスの形式が正しくありません（例: 192.168.1.20）。";
        }

        if (host.Contains(':'))
        {
            return "アドレスの形式が正しくありません。ポート番号は「ポート」欄に入力してください。";
        }

        return host.Any(c => char.IsWhiteSpace(c) || c == '/')
            ? "アドレスに空白や「/」は使えません。"
            : string.Empty;
    }

    /// <summary>Strict literal: a dotted-quad IPv4 or an IPv6 address ("1" or "192.168.1" are not literals).</summary>
    private static bool TryParseIpLiteral(string text, out IPAddress address)
    {
        if (IPAddress.TryParse(text, out var parsed)
            && (parsed.AddressFamily == AddressFamily.InterNetworkV6 || text.Count(c => c == '.') == 3))
        {
            address = parsed;
            return true;
        }

        address = IPAddress.None;
        return false;
    }

    /// <summary>The Service only accepts IP literals, so names are resolved here (IPv4 preferred).</summary>
    private async Task<IPAddress?> ResolveHostAsync(string host)
    {
        if (TryParseIpLiteral(host, out var literal))
        {
            return literal;
        }

        using var cts = new CancellationTokenSource(NameResolutionTimeout);
        try
        {
            var addresses = await HostResolver(host, cts.Token);
            return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault();
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------
    // Paired PCs
    // ------------------------------------------------------------------

    [RelayCommand]
    private async Task RemovePeerAsync(PairedPeerRow? row)
    {
        if (row is null)
        {
            return;
        }

        var confirmed = await UserPrompt.ConfirmAsync(
            "ペアリングを解除",
            $"{row.Name} とのペアリングを解除します。再接続するには PIN でもう一度ペアリングが必要です。",
            "解除する",
            isDestructive: true);
        if (!confirmed)
        {
            return;
        }

        try
        {
            await using var client = await ServiceConnection.ConnectAsync();
            if (await client.RemovePairedPeerAsync(row.FingerprintHex))
            {
                PairedPeers.Remove(row);
                PairedCount = PairedPeers.Count;
                NotifyListState();
                PairedNotice.Show($"{row.Name} とのペアリングを解除しました。", InfoBarSeverity.Success);
            }
            else
            {
                PairedNotice.Show(
                    $"{row.Name} とのペアリングは既に解除されています。一覧を更新します。",
                    InfoBarSeverity.Informational);
                await RefreshNowAsync();
            }
        }
        catch (Exception ex)
        {
            PairedNotice.Show(
                $"{row.Name} とのペアリングを解除できませんでした。{FriendlyError.Describe(ex)}",
                InfoBarSeverity.Error);
        }
    }

    // ------------------------------------------------------------------
    // File transfer (MWB clipboard channel)
    // ------------------------------------------------------------------

    public async Task UploadFilesAsync(string[] paths)
    {
        if (paths.Length == 0)
        {
            return;
        }

        if (IsUploading)
        {
            FileNotice.Show("送信中です。完了してから、もう一度ドロップしてください。", InfoBarSeverity.Warning);
            return;
        }

        var host = FileTargetHost.Trim();
        if (host.Length == 0)
        {
            FileNotice.Show("送信先の PC のアドレスを入力してください。", InfoBarSeverity.Warning);
            return;
        }

        var files = paths.Where(File.Exists).ToArray();
        if (files.Length == 0)
        {
            FileNotice.Show("フォルダーは送信できません。ファイルをドロップしてください。", InfoBarSeverity.Warning);
            return;
        }

        var skipped = paths.Length - files.Length;
        var sent = 0;
        IsUploading = true;
        FileNotice.Clear();
        try
        {
            await using var client = await ServiceConnection.ConnectAsync();
            foreach (var file in files)
            {
                FileDropStatus = $"送信中 ({sent + 1}/{files.Length}): {Path.GetFileName(file)}";
                if (!await client.UploadFileAsync(host, file))
                {
                    FileNotice.Show(
                        $"{SentPrefix(sent)}サービスがファイルを受け付けませんでした。MWB 互換のセキュリティコードが未設定の可能性があります。",
                        InfoBarSeverity.Error);
                    return;
                }

                sent++;
            }

            var skippedNote = skipped > 0 ? $"（フォルダー {skipped} 件は送信していません）" : string.Empty;
            FileNotice.Show(
                $"{files.Length} 件のファイルを {host} に送信しました。{skippedNote}",
                InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            FileNotice.Show($"{SentPrefix(sent)}{FriendlyError.DescribeUploadFailure(ex)}", InfoBarSeverity.Error);
        }
        finally
        {
            IsUploading = false;
            FileDropStatus = FileDropIdleText;
        }
    }

    private static string SentPrefix(int sent) => sent > 0 ? $"{sent} 件は送信済みです。" : string.Empty;
}

/// <summary>An attached PC (<see cref="PeerSnapshot"/>) with its link state.</summary>
public sealed partial class ConnectedPeerRow : ObservableObject
{
    public uint Id { get; init; }

    public string Kind { get; init; } = string.Empty;

    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _kindLabel = string.Empty;
    [ObservableProperty] private string _stateLabel = string.Empty;
    [ObservableProperty] private StatusSeverity _severity;
    [ObservableProperty] private Brush _stateBrush = PeerStatePresentation.NeutralBrush;

    public static ConnectedPeerRow From(PeerSnapshot p)
    {
        var row = new ConnectedPeerRow { Id = p.Id, Kind = p.Kind };
        row.Update(p);
        return row;
    }

    public void Update(PeerSnapshot p)
    {
        var (label, severity) = PeerStatePresentation.Describe(p.State);
        Name = p.Name;
        KindLabel = PeerStatePresentation.KindLabel(p.Kind);
        StateLabel = label;
        Severity = severity;
        StateBrush = PeerStatePresentation.BrushFor(severity);
    }
}

/// <summary>A paired PC from peers.json; its state comes from the live peer list when attached.</summary>
public sealed partial class PairedPeerRow : ObservableObject
{
    public string FingerprintHex { get; init; } = string.Empty;

    [ObservableProperty] private string _idHex = string.Empty;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoveLabel))]
    private string _name = string.Empty;

    [ObservableProperty] private string _fingerprintShort = string.Empty;
    [ObservableProperty] private string _stateLabel = "不明";
    [ObservableProperty] private StatusSeverity _severity = StatusSeverity.Neutral;
    [ObservableProperty] private Brush _stateBrush = PeerStatePresentation.NeutralBrush;
    [ObservableProperty] private string _pairedAt = string.Empty;

    /// <summary>Accessible name and tooltip of the row's remove button.</summary>
    public string RemoveLabel => $"{Name} とのペアリングを解除";

    public static PairedPeerRow From(PairedPeerSnapshot p, PeerSnapshot? runtime)
    {
        var row = new PairedPeerRow
        {
            FingerprintHex = p.FingerprintHex,
            IdHex = $"0x{p.Id:X8}",
        };
        row.Update(p, runtime);
        return row;
    }

    public void Update(PairedPeerSnapshot p, PeerSnapshot? runtime)
    {
        Name = p.Name;
        FingerprintShort = p.FingerprintHex.Length > 20
            ? p.FingerprintHex[..20] + "…"
            : p.FingerprintHex;
        PairedAt = p.PairedAtUnixSeconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds(p.PairedAtUnixSeconds)
                .LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : "—";

        if (runtime is null)
        {
            SetState("未接続", StatusSeverity.Neutral);
        }
        else
        {
            var (label, severity) = PeerStatePresentation.Describe(runtime.State);
            SetState(label, severity);
        }
    }

    /// <summary>The Service cannot be read, so whether this PC is attached is not known.</summary>
    public void MarkUnknown() => SetState("不明", StatusSeverity.Neutral);

    private void SetState(string label, StatusSeverity severity)
    {
        StateLabel = label;
        Severity = severity;
        StateBrush = PeerStatePresentation.BrushFor(severity);
    }
}

/// <summary>Finds the addresses another PC can use to reach this one.</summary>
internal static class LocalAddressFinder
{
    /// <summary>
    /// IPv4 unicast addresses of interfaces that are up, excluding loopback and
    /// tunnel interfaces; addresses on an interface with a default gateway first.
    /// </summary>
    internal static IReadOnlyList<string> FindLanIPv4()
    {
        try
        {
            var routed = new List<string>();
            var other = new List<string>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var properties = nic.GetIPProperties();
                var hasGateway = properties.GatewayAddresses.Any(
                    g => g.Address.AddressFamily == AddressFamily.InterNetwork
                        && !g.Address.Equals(IPAddress.Any));
                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (!IsUsableLanAddress(unicast.Address))
                    {
                        continue;
                    }

                    var text = unicast.Address.ToString();
                    var target = hasGateway ? routed : other;
                    if (!routed.Contains(text) && !other.Contains(text))
                    {
                        target.Add(text);
                    }
                }
            }

            routed.AddRange(other);
            return routed;
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    /// <summary>IPv4, not loopback, not unspecified, not 169.254.0.0/16 (no DHCP lease).</summary>
    internal static bool IsUsableLanAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork
            || IPAddress.IsLoopback(address)
            || address.Equals(IPAddress.Any))
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        return !(bytes[0] == 169 && bytes[1] == 254);
    }
}
