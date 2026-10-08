using OtakKvm.App.ViewModels;
using OtakKvm.Ipc;

namespace OtakKvm.App.Tests;

public class GeneralViewModelTests
{
    [Fact]
    public async Task Refresh_ServiceNotRunning_ShowsTheFriendlyMessage()
    {
        using var _pipe = ServiceConnection.UsePipe($"otak-kvm-test-{Guid.NewGuid():N}");
        var vm = new GeneralViewModel();

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.IsConnected.ShouldBeFalse();
        vm.StatusLine.ShouldBe(FriendlyError.ServiceUnavailable);
        vm.ShowCaptureOffWarning.ShouldBeFalse();
        vm.NoPeersVisible.ShouldBeFalse("'no PCs connected' is not known while the Service is down");
        // The load has finished (and failed); "loading…" would claim it is still going.
        vm.SelfName.ShouldBe(Environment.MachineName);
        vm.SelfIdHex.ShouldBeEmpty();
    }

    [Fact]
    public async Task Refresh_ServiceGoesAway_ForgetsTheServiceReportedIdentity()
    {
        var service = new FakeStatusService(FakeStatusService.Snapshot(captureEnabled: true));
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = new GeneralViewModel();
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelfIdHex.ShouldNotBeEmpty();

        await service.DisposeAsync();
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.IsConnected.ShouldBeFalse();
        vm.SelfIdHex.ShouldBeEmpty("an ID shown next to 'cannot connect' looks current but is not");
        vm.SelfName.ShouldBe(Environment.MachineName);
    }

    [Fact]
    public async Task Refresh_CaptureOff_WarnsThatThisPcCannotControlOthers()
    {
        await using var service = new FakeStatusService(FakeStatusService.Snapshot(captureEnabled: false));
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = new GeneralViewModel();

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.IsConnected.ShouldBeTrue();
        vm.ShowCaptureOffWarning.ShouldBeTrue();
    }

    [Fact]
    public async Task Refresh_CaptureOn_ShowsNoWarning()
    {
        await using var service = new FakeStatusService(FakeStatusService.Snapshot(captureEnabled: true));
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = new GeneralViewModel();

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.IsConnected.ShouldBeTrue();
        vm.ShowCaptureOffWarning.ShouldBeFalse();
    }

    [Fact]
    public async Task Refresh_PeerRows_UseTheSharedJapaneseLabels()
    {
        await using var service = new FakeStatusService(FakeStatusService.Snapshot(
            captureEnabled: true,
            new PeerSnapshot(1, "desk", "Native", "Connected"),
            new PeerSnapshot(2, "old-pc", "Legacy", "Lost")));
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = new GeneralViewModel();

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.Peers.Count.ShouldBe(2);
        var desk = vm.Peers.Single(p => p.Id == 1);
        desk.State.ShouldBe("接続済み");
        desk.Kind.ShouldBe("otak-kvm (QUIC)");
        desk.StateBrush.ShouldBeSameAs(PeerStatePresentation.OkBrush);
        var old = vm.Peers.Single(p => p.Id == 2);
        old.State.ShouldBe("切断（再接続中）");
        old.Kind.ShouldBe("MWB 互換");
        old.StateBrush.ShouldBeSameAs(PeerStatePresentation.ErrorBrush);
        vm.StatusLine.ShouldBe("サービス稼働中 — 1 台の PC と接続中");
    }

    [Fact]
    public async Task Restart_Declined_NeverAsksTheService()
    {
        await using var service = new FakeStatusService();
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        PromptRequest? asked = null;
        using var _prompt = UserPrompt.Use(request =>
        {
            asked = request;
            return Task.FromResult(false);
        });
        var vm = new GeneralViewModel();

        await vm.RestartServiceCommand.ExecuteAsync(null);

        asked.ShouldNotBeNull();
        asked.PrimaryText.ShouldBe("再起動する");
        service.RestartCalls.ShouldBe(0);
        vm.HasRestartInfo.ShouldBeFalse();
    }

    [Fact]
    public async Task Restart_Confirmed_WaitsForTheServiceToGoDownAndComeBack()
    {
        // The down window must outlast one probe's connect wait, or the probe
        // simply waits for the new process. Installed, SCM restarts after 5 s
        // (build/installer/install-service.ps1).
        await using var service = new FakeStatusService();
        service.OnRestartRequested = async () =>
        {
            await service.StopAsync();
            await Task.Delay(ServiceConnection.ConnectTimeout + TimeSpan.FromSeconds(1));
            service.StartAgain();
        };
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(true));
        var vm = new GeneralViewModel();

        var restart = vm.RestartServiceCommand.ExecuteAsync(null);
        var finished = await Task.WhenAny(restart, Task.Delay(TimeSpan.FromSeconds(30)));

        finished.ShouldBeSameAs(restart, "the restart never finished");
        service.RestartCalls.ShouldBe(1);
        vm.RestartStatus.ShouldStartWith("サービスを再起動しました");
        vm.IsBusy.ShouldBeFalse();
    }
}
