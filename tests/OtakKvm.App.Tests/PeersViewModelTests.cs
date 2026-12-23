using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using OtakKvm.App.ViewModels;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;
using InfoBarSeverity = Wpf.Ui.Controls.InfoBarSeverity;

namespace OtakKvm.App.Tests;

public class PeersViewModelTests
{
    private const string Fingerprint =
        "aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899";

    private static readonly PairedPeerSnapshot DeskPc =
        new(0xAABBCCDDu, "Desk-PC", Fingerprint, 1_700_000_000);

    // ------------------------------------------------------------------
    // Join: validation happens before any IPC
    // ------------------------------------------------------------------

    public enum Field { Host, Port, Pin }

    public static TheoryData<string, string, string, Field> InvalidJoinInputs() => new()
    {
        { "", "15201", "123456", Field.Host },
        { "   ", "15201", "123456", Field.Host },
        { "192.168.1", "15201", "123456", Field.Host },
        { "192.168.1.5:15201", "15201", "123456", Field.Host },
        { "192.0.2.10", "15201", "12345", Field.Pin },
        { "192.0.2.10", "15201", "1234567", Field.Pin },
        { "192.0.2.10", "15201", "12a456", Field.Pin },
        { "192.0.2.10", "15201", "１２３４５６", Field.Pin },
        { "192.0.2.10", "15201", "", Field.Pin },
        { "192.0.2.10", "0", "123456", Field.Port },
        { "192.0.2.10", "65536", "123456", Field.Port },
        { "192.0.2.10", "abc", "123456", Field.Port },
        { "192.0.2.10", "", "123456", Field.Port },
    };

    [Theory]
    [MemberData(nameof(InvalidJoinInputs))]
    public async Task Join_InvalidInput_ShowsFieldErrorAndNeverCallsTheService(
        string host, string port, string pin, Field field)
    {
        await using var service = new FakePeersService();
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = NewViewModel();
        vm.JoinHost = host;
        vm.JoinPort = port;
        vm.JoinPin = pin;

        await vm.JoinCommand.ExecuteAsync(null);

        service.JoinCalls.ShouldBe(0);
        var error = field switch
        {
            Field.Host => vm.JoinHostError,
            Field.Port => vm.JoinPortError,
            _ => vm.JoinPinError,
        };
        error.ShouldNotBeNullOrWhiteSpace();
        vm.IsJoining.ShouldBeFalse();
    }

    [Fact]
    public async Task Join_ValidIpLiteral_CallsJoinPeerExactlyOnce()
    {
        await using var service = new FakePeersService();
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = NewViewModel();
        vm.JoinHost = " 192.0.2.10 ";
        vm.JoinPin = "123456";

        await vm.JoinCommand.ExecuteAsync(null);

        service.JoinCalls.ShouldBe(1);
        service.LastJoinHost.ShouldBe("192.0.2.10");
        service.LastJoinPort.ShouldBe(15201);
        service.LastJoinPin.ShouldBe("123456");
        vm.JoinHostError.ShouldBeEmpty();
        vm.JoinPinError.ShouldBeEmpty();
    }

    [Fact]
    public async Task Join_Success_NamesTheRemotePcClearsThePinAndRefreshesThePairedList()
    {
        await using var service = new FakePeersService();
        service.OnJoin = () =>
        {
            service.Paired = [DeskPc];
            return new JoinResult(true, "Desk-PC", Fingerprint, null);
        };
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = NewViewModel();
        vm.JoinHost = "192.0.2.10";
        vm.JoinPin = "123456";

        await vm.JoinCommand.ExecuteAsync(null);

        vm.JoinNotice.Severity.ShouldBe(InfoBarSeverity.Success);
        vm.JoinNotice.Text.ShouldContain("Desk-PC");
        vm.JoinPin.ShouldBeEmpty();
        vm.PairedPeers.Select(p => p.Name).ShouldBe(["Desk-PC"]);
        vm.IsJoining.ShouldBeFalse();
    }

    [Fact]
    public async Task Join_HostName_IsResolvedToIpv4BeforeCallingTheService()
    {
        await using var service = new FakePeersService();
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = NewViewModel();
        vm.HostResolver = (_, _) => Task.FromResult(new[]
        {
            IPAddress.Parse("2001:db8::1"),
            IPAddress.Parse("192.0.2.77"),
        });
        vm.JoinHost = "desk-pc";
        vm.JoinPin = "123456";

        await vm.JoinCommand.ExecuteAsync(null);

        service.JoinCalls.ShouldBe(1);
        service.LastJoinHost.ShouldBe("192.0.2.77");
    }

    [Fact]
    public async Task Join_HostNameThatDoesNotResolve_ShowsTheHintAndNeverCallsTheService()
    {
        await using var service = new FakePeersService();
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = NewViewModel();
        vm.HostResolver = (_, _) => throw new SocketException((int)SocketError.HostNotFound);
        vm.JoinHost = "nas.invalid";
        vm.JoinPin = "123456";

        await vm.JoinCommand.ExecuteAsync(null);

        service.JoinCalls.ShouldBe(0);
        vm.JoinHostError.ShouldBe("「nas.invalid」の名前を解決できませんでした。IP アドレスを入力してください。");
        vm.JoinNotice.IsOpen.ShouldBeFalse();
        vm.IsJoining.ShouldBeFalse();
    }

    [Theory]
    [InlineData("PIN is unknown or expired")]
    [InlineData("QuicException: Connection timed out")]
    [InlineData(null)]
    public async Task Join_Failure_ShowsFriendlyTextWithoutExceptionNames(string? reason)
    {
        await using var service = new FakePeersService();
        service.OnJoin = () => new JoinResult(false, null, null, reason);
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = NewViewModel();
        vm.JoinHost = "192.0.2.10";
        vm.JoinPin = "123456";

        await vm.JoinCommand.ExecuteAsync(null);

        vm.JoinNotice.Severity.ShouldBe(InfoBarSeverity.Error);
        vm.JoinNotice.Text.ShouldBe(FriendlyError.DescribeJoinFailure(reason));
        vm.JoinNotice.Text.ShouldNotContain("Exception");
        vm.JoinPin.ShouldBe("123456", "a failed attempt keeps the PIN so the user can retry");
    }

    [Fact]
    public async Task Join_ServiceDown_ShowsTheServiceUnavailableText()
    {
        using var _pipe = ServiceConnection.UsePipe($"otak-kvm-test-{Guid.NewGuid():N}");
        var vm = NewViewModel();
        vm.JoinHost = "192.0.2.10";
        vm.JoinPin = "123456";

        await vm.JoinCommand.ExecuteAsync(null);

        vm.JoinNotice.Severity.ShouldBe(InfoBarSeverity.Error);
        vm.JoinNotice.Text.ShouldBe(FriendlyError.ServiceUnavailable);
        vm.IsJoining.ShouldBeFalse();
    }

    // ------------------------------------------------------------------
    // Paired PCs: removal needs confirmation and reports its outcome
    // ------------------------------------------------------------------

    [Fact]
    public async Task RemovePeer_PromptDeclined_DoesNotCallTheService()
    {
        await using var service = new FakePeersService { Paired = [DeskPc] };
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = NewViewModel();
        await vm.RefreshPeersCommand.ExecuteAsync(null);
        var row = vm.PairedPeers.Single();

        await vm.RemovePeerCommand.ExecuteAsync(row);

        service.RemoveCalls.ShouldBe(0);
        vm.PairedPeers.ShouldContain(row);
        vm.PairedNotice.IsOpen.ShouldBeFalse();
    }

    [Fact]
    public async Task RemovePeer_PromptConfirmed_RemovesThePairingOnce()
    {
        await using var service = new FakePeersService { Paired = [DeskPc] };
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        PromptRequest? asked = null;
        using var _prompt = UserPrompt.Use(request =>
        {
            asked = request;
            return Task.FromResult(true);
        });
        var vm = NewViewModel();
        await vm.RefreshPeersCommand.ExecuteAsync(null);
        var row = vm.PairedPeers.Single();

        await vm.RemovePeerCommand.ExecuteAsync(row);

        service.RemoveCalls.ShouldBe(1);
        service.LastRemovedFingerprint.ShouldBe(Fingerprint);
        vm.PairedPeers.ShouldBeEmpty();
        vm.PairedCount.ShouldBe(0);
        vm.PairedNotice.Severity.ShouldBe(InfoBarSeverity.Success);
        vm.PairedNotice.Text.ShouldContain("Desk-PC");
        asked.ShouldNotBeNull();
        asked.Title.ShouldBe("ペアリングを解除");
        asked.Message.ShouldBe(
            "Desk-PC とのペアリングを解除します。再接続するには PIN でもう一度ペアリングが必要です。");
        asked.PrimaryText.ShouldBe("解除する");
        asked.IsDestructive.ShouldBeTrue();
    }

    [Fact]
    public async Task RemovePeer_ServiceFails_ShowsAFriendlyErrorAndKeepsTheRow()
    {
        await using var service = new FakePeersService { Paired = [DeskPc], RemoveFails = true };
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(true));
        var vm = NewViewModel();
        await vm.RefreshPeersCommand.ExecuteAsync(null);
        var row = vm.PairedPeers.Single();

        await vm.RemovePeerCommand.ExecuteAsync(row);

        vm.PairedNotice.IsOpen.ShouldBeTrue();
        vm.PairedNotice.Severity.ShouldBe(InfoBarSeverity.Error);
        vm.PairedNotice.Text.ShouldContain("Desk-PC");
        vm.PairedNotice.Text.ShouldNotContain("Exception");
        vm.PairedPeers.ShouldContain(row);
    }

    [Fact]
    public async Task RemovePeer_ServiceDown_ShowsTheServiceUnavailableText()
    {
        using var _pipe = ServiceConnection.UsePipe($"otak-kvm-test-{Guid.NewGuid():N}");
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(true));
        var vm = NewViewModel();
        var row = PairedPeerRow.From(DeskPc, null);
        vm.PairedPeers.Add(row);

        await vm.RemovePeerCommand.ExecuteAsync(row);

        vm.PairedNotice.Severity.ShouldBe(InfoBarSeverity.Error);
        vm.PairedNotice.Text.ShouldContain(FriendlyError.ServiceUnavailable);
        vm.PairedPeers.ShouldContain(row);
    }

    // ------------------------------------------------------------------
    // Refresh: states come from PeerStatePresentation; failure leaves nothing live
    // ------------------------------------------------------------------

    [Fact]
    public async Task Refresh_ShowsStateAndKindThroughPeerStatePresentation()
    {
        await using var service = new FakePeersService
        {
            Paired = [DeskPc, new PairedPeerSnapshot(0x11111111u, "Laptop", new string('c', 64), 0)],
            Peers =
            [
                new PeerSnapshot(0xAABBCCDDu, "Desk-PC", "Native", "Connected"),
                new PeerSnapshot(0xAABBCCDDu, "Desk-PC", "Legacy", "Lost"),
                new PeerSnapshot(0x22222222u, "Old-XP", "Legacy", "Degraded"),
            ],
            NativeEndpoint = "0.0.0.0:15201",
            LegacyEndpoint = "[::]:15199",
        };
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = NewViewModel();

        await vm.RefreshPeersCommand.ExecuteAsync(null);

        vm.HasRefreshError.ShouldBeFalse();
        vm.ConnectedPeers.Count.ShouldBe(3);
        var native = vm.ConnectedPeers.Single(r => r.Name == "Desk-PC" && r.Kind == "Native");
        native.StateLabel.ShouldBe(PeerStatePresentation.Describe("Connected").Label);
        native.StateBrush.ShouldBe(PeerStatePresentation.BrushFor(StatusSeverity.Ok));
        native.KindLabel.ShouldBe(PeerStatePresentation.KindLabel("Native"));
        var xp = vm.ConnectedPeers.Single(r => r.Name == "Old-XP");
        xp.StateLabel.ShouldBe(PeerStatePresentation.Describe("Degraded").Label);
        xp.KindLabel.ShouldBe(PeerStatePresentation.KindLabel("Legacy"));

        // A PC attached over two transports shows its best link state.
        vm.PairedPeers.Single(r => r.Name == "Desk-PC").StateLabel
            .ShouldBe(PeerStatePresentation.Describe("Connected").Label);
        vm.PairedPeers.Single(r => r.Name == "Laptop").StateLabel.ShouldBe("未接続");

        vm.NativePortText.ShouldBe("otak-kvm (QUIC): UDP 15201");
        vm.LegacyPortText.ShouldBe("MWB 互換: TCP 15199");
    }

    [Fact]
    public async Task Refresh_ServiceDown_ShowsErrorStateAndNoRowClaimsALiveState()
    {
        using var _pipe = ServiceConnection.UsePipe($"otak-kvm-test-{Guid.NewGuid():N}");
        var vm = NewViewModel();

        await vm.RefreshPeersCommand.ExecuteAsync(null);

        vm.HasRefreshError.ShouldBeTrue();
        vm.RefreshError.ShouldBe(FriendlyError.ServiceUnavailable);
        vm.RefreshErrorTitle.ShouldBe("ペアリング情報を読み込めません");
        vm.ConnectedPeers.ShouldBeEmpty();
        vm.PairedPeers.ShouldBeEmpty();
        vm.ShowNoConnected.ShouldBeFalse("an empty list is unknown, not a fact, while the Service is unreachable");
        vm.ShowNoPaired.ShouldBeFalse();
    }

    [Fact]
    public async Task Refresh_ServiceGoesDown_RemovesLiveStatesFromEveryRow()
    {
        var service = new FakePeersService
        {
            Paired = [DeskPc],
            Peers = [new PeerSnapshot(0xAABBCCDDu, "Desk-PC", "Native", "Connected")],
        };
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = NewViewModel();
        await vm.RefreshPeersCommand.ExecuteAsync(null);
        vm.ConnectedPeers.Count.ShouldBe(1);
        vm.PairedPeers.Single().Severity.ShouldBe(StatusSeverity.Ok);

        await service.DisposeAsync();
        await vm.RefreshPeersCommand.ExecuteAsync(null);

        vm.RefreshError.ShouldBe(FriendlyError.ServiceUnavailable);
        vm.ConnectedPeers.ShouldBeEmpty();
        var paired = vm.PairedPeers.Single();
        paired.StateLabel.ShouldBe("不明");
        paired.Severity.ShouldBe(StatusSeverity.Neutral);
        paired.StateBrush.ShouldBe(PeerStatePresentation.BrushFor(StatusSeverity.Neutral));
        vm.ShowNoConnected.ShouldBeFalse();
    }

    [Fact]
    public async Task Refresh_RecoversAfterTheServiceReturns()
    {
        var pipe = $"otak-kvm-test-{Guid.NewGuid():N}";
        using var _pipe = ServiceConnection.UsePipe(pipe);
        var vm = NewViewModel();
        await vm.RefreshPeersCommand.ExecuteAsync(null);
        vm.HasRefreshError.ShouldBeTrue();

        await using var service = new FakePeersService(pipe) { Paired = [DeskPc] };
        await vm.RefreshPeersCommand.ExecuteAsync(null);

        vm.HasRefreshError.ShouldBeFalse();
        vm.RefreshError.ShouldBeEmpty();
        vm.PairedPeers.Count.ShouldBe(1);
        vm.ShowNoConnected.ShouldBeTrue();
    }

    // ------------------------------------------------------------------
    // Invite PIN: countdown, expiry, cancel
    // ------------------------------------------------------------------

    [Fact]
    public async Task Invite_CountsDownThenHidesTheExpiredPin()
    {
        var clock = new ManualTime(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero));
        await using var service = new FakePeersService();
        service.OnBeginInvite = () => new InvitationSnapshot("123456", clock.GetUtcNow().AddMinutes(5));
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = NewViewModel(clock);

        await vm.BeginInviteCommand.ExecuteAsync(null);

        vm.HasInvite.ShouldBeTrue();
        vm.InvitePin.ShouldBe("123456");
        vm.InviteExpiry.ShouldBe("有効期限 残り 5:00");

        clock.Advance(TimeSpan.FromSeconds(61));
        vm.UpdateInviteCountdown();
        vm.InviteExpiry.ShouldBe("有効期限 残り 3:59");
        vm.HasInvite.ShouldBeTrue();

        clock.Advance(TimeSpan.FromSeconds(238));
        vm.UpdateInviteCountdown();
        vm.InviteExpiry.ShouldBe("有効期限 残り 0:01");

        clock.Advance(TimeSpan.FromSeconds(1));
        vm.UpdateInviteCountdown();
        vm.HasInvite.ShouldBeFalse();
        vm.InvitePin.ShouldBeEmpty();
        vm.PinExpired.ShouldBeTrue();
        PeersViewModel.InviteExpiredMessage.ShouldBe("PIN の有効期限が切れました。もう一度発行してください。");
    }

    [Fact]
    public async Task Invite_IssuingAgainAfterExpiryShowsTheNewPin()
    {
        var clock = new ManualTime(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero));
        await using var service = new FakePeersService();
        service.OnBeginInvite = () => new InvitationSnapshot("654321", clock.GetUtcNow().AddMinutes(5));
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = NewViewModel(clock);
        await vm.BeginInviteCommand.ExecuteAsync(null);
        clock.Advance(TimeSpan.FromMinutes(6));
        vm.UpdateInviteCountdown();
        vm.PinExpired.ShouldBeTrue();

        await vm.BeginInviteCommand.ExecuteAsync(null);

        vm.PinExpired.ShouldBeFalse();
        vm.HasInvite.ShouldBeTrue();
        vm.InvitePin.ShouldBe("654321");
        service.BeginInviteCalls.ShouldBe(2);
    }

    [Fact]
    public async Task Invite_Cancel_TellsTheServiceAndHidesThePin()
    {
        await using var service = new FakePeersService();
        service.OnBeginInvite = () => new InvitationSnapshot("123456", DateTimeOffset.UtcNow.AddMinutes(5));
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = NewViewModel();
        await vm.BeginInviteCommand.ExecuteAsync(null);

        await vm.CancelInviteCommand.ExecuteAsync(null);

        service.CancelInviteCalls.ShouldBe(1);
        service.LastCancelledPin.ShouldBe("123456");
        vm.HasInvite.ShouldBeFalse();
        vm.InvitePin.ShouldBeEmpty();
        vm.PinExpired.ShouldBeFalse();
    }

    [Fact]
    public async Task Invite_CancelFails_KeepsThePinAndShowsAFriendlyError()
    {
        await using var service = new FakePeersService { CancelFails = true };
        service.OnBeginInvite = () => new InvitationSnapshot("123456", DateTimeOffset.UtcNow.AddMinutes(5));
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = NewViewModel();
        await vm.BeginInviteCommand.ExecuteAsync(null);

        await vm.CancelInviteCommand.ExecuteAsync(null);

        vm.HasInvite.ShouldBeTrue("the PIN may still be valid on the Service");
        vm.InviteNotice.Severity.ShouldBe(InfoBarSeverity.Error);
        vm.InviteNotice.Text.ShouldNotContain("Exception");
    }

    [Fact]
    public async Task Invite_ServiceDown_ShowsTheServiceUnavailableText()
    {
        using var _pipe = ServiceConnection.UsePipe($"otak-kvm-test-{Guid.NewGuid():N}");
        var vm = NewViewModel();

        await vm.BeginInviteCommand.ExecuteAsync(null);

        vm.HasInvite.ShouldBeFalse();
        vm.InvitePin.ShouldBeEmpty();
        vm.InviteNotice.Severity.ShouldBe(InfoBarSeverity.Error);
        vm.InviteNotice.Text.ShouldBe(FriendlyError.ServiceUnavailable);
        vm.IsInviting.ShouldBeFalse();
    }

    // ------------------------------------------------------------------
    // This PC's addresses
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("192.168.1.5", true)]
    [InlineData("10.0.0.2", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("169.254.10.20", false)]
    [InlineData("fe80::1", false)]
    [InlineData("2001:db8::1", false)]
    public void LocalAddressFinder_OnlyUsableLanIPv4AddressesAreOffered(string address, bool usable)
    {
        LocalAddressFinder.IsUsableLanAddress(IPAddress.Parse(address)).ShouldBe(usable);
    }

    [Theory]
    [InlineData("0.0.0.0:15201", 15201)]
    [InlineData("[::]:15199", 15199)]
    [InlineData("192.168.1.5:15101", 15101)]
    [InlineData("garbage", null)]
    [InlineData(null, null)]
    public void ParsePort_ReadsThePortFromAnEndpointString(string? endpoint, int? port)
    {
        PeersViewModel.ParsePort(endpoint).ShouldBe(port);
    }

    [Fact]
    public void ListenDescriptions_NameTheRightProtocols()
    {
        PeersViewModel.DescribeNativeListen("0.0.0.0:15201").ShouldBe("otak-kvm (QUIC): UDP 15201");
        PeersViewModel.DescribeLegacyListen("0.0.0.0:15101").ShouldBe("MWB 互換: TCP 15101");
        PeersViewModel.DescribeNativeListen(null).ShouldNotContain("UDP");
        PeersViewModel.DescribeNativeListen("0.0.0.0:15201").ShouldNotContain("TCP");
        PeersViewModel.DescribeNativeListen("0.0.0.0:15201").ShouldNotContain("TLS");
    }

    [Fact]
    public void CopyAddress_WithoutAWpfApplication_DoesNothing()
    {
        var vm = NewViewModel();

        vm.CopyAddressCommand.Execute("192.168.1.5");

        vm.CopyStatus.ShouldBeEmpty();
    }

    // ------------------------------------------------------------------
    // File transfer
    // ------------------------------------------------------------------

    [Fact]
    public async Task Upload_SendsEachFileAndReportsSuccess()
    {
        await using var service = new FakePeersService();
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        using var temp = new TempFile();
        var vm = NewViewModel();
        vm.FileTargetHost = " 192.0.2.10 ";

        await vm.UploadFilesAsync([temp.Path]);

        service.UploadCalls.ShouldBe(1);
        service.LastUploadHost.ShouldBe("192.0.2.10");
        vm.FileNotice.Severity.ShouldBe(InfoBarSeverity.Success);
        vm.IsUploading.ShouldBeFalse();
        vm.FileDropStatus.ShouldBe("ここへファイルをドロップして送信");
    }

    [Fact]
    public async Task Upload_ServiceRefuses_ReportsFailureNotSuccess()
    {
        await using var service = new FakePeersService { UploadResult = false };
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        using var temp = new TempFile();
        var vm = NewViewModel();
        vm.FileTargetHost = "192.0.2.10";

        await vm.UploadFilesAsync([temp.Path]);

        vm.FileNotice.Severity.ShouldBe(InfoBarSeverity.Error);
        vm.FileNotice.Text.ShouldNotContain("送信しました");
    }

    [Theory]
    [InlineData(FileUploadFailure.UnknownTarget, "送信先")]
    [InlineData(FileUploadFailure.Unreadable, "読み取れません")]
    [InlineData(FileUploadFailure.TooLarge, "100 MB")]
    [InlineData(FileUploadFailure.Unreachable, "接続できません")]
    [InlineData(FileUploadFailure.NotReceived, "受け取りませんでした")]
    public async Task Upload_ThatFails_SaysWhyInJapanese(string failure, string expected)
    {
        await using var service = new FakePeersService { UploadFailure = failure };
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        using var temp = new TempFile();
        var vm = NewViewModel();
        vm.FileTargetHost = "192.0.2.10";

        await vm.UploadFilesAsync([temp.Path]);

        vm.FileNotice.Severity.ShouldBe(InfoBarSeverity.Error);
        vm.FileNotice.Text.ShouldContain(expected);
        vm.FileNotice.Text.ShouldNotContain(failure);
    }

    [Fact]
    public async Task Upload_ServiceDown_ShowsTheServiceUnavailableText()
    {
        using var _pipe = ServiceConnection.UsePipe($"otak-kvm-test-{Guid.NewGuid():N}");
        using var temp = new TempFile();
        var vm = NewViewModel();
        vm.FileTargetHost = "192.0.2.10";

        await vm.UploadFilesAsync([temp.Path]);

        vm.FileNotice.Severity.ShouldBe(InfoBarSeverity.Error);
        vm.FileNotice.Text.ShouldBe(FriendlyError.ServiceUnavailable);
        vm.IsUploading.ShouldBeFalse();
    }

    [Fact]
    public async Task Upload_WithoutTargetOrWithOnlyFolders_NeverCallsTheService()
    {
        await using var service = new FakePeersService();
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        using var temp = new TempFile();
        var vm = NewViewModel();

        await vm.UploadFilesAsync([temp.Path]);
        vm.FileNotice.Severity.ShouldBe(InfoBarSeverity.Warning);
        vm.FileNotice.Text.ShouldContain("送信先");

        vm.FileTargetHost = "192.0.2.10";
        await vm.UploadFilesAsync([Path.GetDirectoryName(temp.Path)!]);
        vm.FileNotice.Severity.ShouldBe(InfoBarSeverity.Warning);
        vm.FileNotice.Text.ShouldContain("フォルダー");

        service.UploadCalls.ShouldBe(0);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static PeersViewModel NewViewModel(TimeProvider? time = null)
    {
        var vm = time is null ? new PeersViewModel() : new PeersViewModel(time);
        vm.HostResolver = (_, _) => Task.FromResult(new[] { IPAddress.Loopback });
        return vm;
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class TempFile : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"otak-kvm-peers-test-{Guid.NewGuid():N}.txt");

        public TempFile() => File.WriteAllText(Path, "hello");

        public void Dispose()
        {
            try
            {
                File.Delete(Path);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>In-process Service stand-in that counts the calls the Peers page makes.</summary>
    private sealed class FakePeersService : IAsyncDisposable
    {
        private readonly NdjsonRpcServer _server;
        private int _beginInviteCalls;
        private int _cancelInviteCalls;
        private int _joinCalls;
        private int _removeCalls;
        private int _uploadCalls;

        public FakePeersService(string? pipe = null)
        {
            Pipe = pipe ?? $"otak-kvm-test-{Guid.NewGuid():N}";
            _server = new NdjsonRpcServer(Pipe);
            Register();
            _server.Start();
            TestPipe.WaitUntilListening(Pipe);
        }

        public string Pipe { get; }

        public IReadOnlyList<PairedPeerSnapshot> Paired { get; set; } = [];

        public IReadOnlyList<PeerSnapshot> Peers { get; set; } = [];

        public string? NativeEndpoint { get; set; } = "0.0.0.0:15201";

        public string? LegacyEndpoint { get; set; } = "0.0.0.0:15101";

        public Func<JoinResult> OnJoin { get; set; } =
            () => new JoinResult(true, "Remote-PC", new string('b', 64), null);

        public Func<InvitationSnapshot> OnBeginInvite { get; set; } =
            () => new InvitationSnapshot("123456", DateTimeOffset.UtcNow.AddMinutes(5));

        public bool CancelFails { get; set; }

        public bool RemoveFails { get; set; }

        public bool UploadResult { get; set; } = true;

        public string? UploadFailure { get; set; }

        public int BeginInviteCalls => Volatile.Read(ref _beginInviteCalls);

        public int CancelInviteCalls => Volatile.Read(ref _cancelInviteCalls);

        public int JoinCalls => Volatile.Read(ref _joinCalls);

        public int RemoveCalls => Volatile.Read(ref _removeCalls);

        public int UploadCalls => Volatile.Read(ref _uploadCalls);

        public string? LastJoinHost { get; private set; }

        public int? LastJoinPort { get; private set; }

        public string? LastJoinPin { get; private set; }

        public string? LastRemovedFingerprint { get; private set; }

        public string? LastCancelledPin { get; private set; }

        public string? LastUploadHost { get; private set; }

        public ValueTask DisposeAsync() => _server.DisposeAsync();

        private void Register()
        {
            _server.RegisterMethod<IReadOnlyList<PairedPeerSnapshot>>(
                "listPairedPeers", (_, _) => Task.FromResult(Paired));
            _server.RegisterMethod<ServiceStatusSnapshot>("getState", (_, _) => Task.FromResult(
                new ServiceStatusSnapshot(
                    0x01020304u, "This-PC", NativeEndpoint, LegacyEndpoint, null, true, Peers)));
            _server.RegisterMethod<InvitationSnapshot>("beginInvite", (_, _) =>
            {
                Interlocked.Increment(ref _beginInviteCalls);
                return Task.FromResult(OnBeginInvite());
            });
            _server.RegisterMethod<bool>("cancelInvite", (p, _) =>
            {
                Interlocked.Increment(ref _cancelInviteCalls);
                if (CancelFails)
                {
                    throw new InvalidOperationException("cancel failed");
                }

                LastCancelledPin = p?.GetProperty("pin").GetString();
                return Task.FromResult(true);
            });
            _server.RegisterMethod<JoinResult>("joinPeer", (p, _) =>
            {
                Interlocked.Increment(ref _joinCalls);
                LastJoinHost = p?.GetProperty("host").GetString();
                LastJoinPort = p?.GetProperty("port").GetInt32();
                LastJoinPin = p?.GetProperty("pin").GetString();
                return Task.FromResult(OnJoin());
            });
            _server.RegisterMethod<bool>("removePairedPeer", (p, _) =>
            {
                Interlocked.Increment(ref _removeCalls);
                if (RemoveFails)
                {
                    throw new InvalidOperationException("disk full");
                }

                LastRemovedFingerprint = p?.GetProperty("fingerprintHex").GetString();
                Paired = Paired.Where(x => x.FingerprintHex != LastRemovedFingerprint).ToArray();
                return Task.FromResult(true);
            });
            _server.RegisterMethod<bool>("uploadFile", (p, _) =>
            {
                Interlocked.Increment(ref _uploadCalls);
                LastUploadHost = p?.GetProperty("host").GetString();
                return UploadFailure is null
                    ? Task.FromResult(UploadResult)
                    : throw new InvalidOperationException(UploadFailure);
            });
        }
    }
}
