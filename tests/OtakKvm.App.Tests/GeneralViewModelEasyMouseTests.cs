using OtakKvm.App.ViewModels;
using OtakKvm.Ipc;

namespace OtakKvm.App.Tests;

/// <summary>The Easy Mouse selector on the General page (#48).</summary>
public class GeneralViewModelEasyMouseTests
{
    [Fact]
    public async Task Refresh_ShowsTheServiceMode_WithoutSendingItBack()
    {
        await using var service = new FakeStatusService(
            FakeStatusService.Snapshot() with { EasyMouseMode = "Ctrl" });
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = new GeneralViewModel();

        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedEasyMouseMode.ShouldBe("Ctrl");
        vm.IsEasyMouseEditable.ShouldBeTrue();

        // The hotkey changed it on the Service; the next poll follows.
        service.State = service.State with { EasyMouseMode = "Disable" };
        await vm.RefreshCommand.ExecuteAsync(null);
        await vm.EasyMouseChange;

        vm.SelectedEasyMouseMode.ShouldBe("Disable");
        service.EasyMouseRequests.ShouldBeEmpty("a polled mode must not be sent back to the Service");
    }

    [Fact]
    public async Task ChoosingAMode_SendsItOnce_AndKeepsItAfterTheNextPoll()
    {
        await using var service = new FakeStatusService();
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = new GeneralViewModel();
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedEasyMouseMode.ShouldBe("Enable");

        vm.SelectedEasyMouseMode = "Ctrl";
        await vm.EasyMouseChange;

        service.EasyMouseRequests.ShouldBe(["Ctrl"]);
        vm.EasyMouseNote.ShouldContain("Ctrl を押している間だけ切り替える");

        await vm.RefreshCommand.ExecuteAsync(null);
        await vm.EasyMouseChange;

        vm.SelectedEasyMouseMode.ShouldBe("Ctrl");
        vm.HasEasyMouseNote.ShouldBeTrue("the note is about the mode still shown");
        service.EasyMouseRequests.ShouldBe(["Ctrl"]);
    }

    [Fact]
    public async Task ARefusedChange_SaysSo_AndTheNextPollShowsTheServiceMode()
    {
        await using var service = new FakeStatusService { AcceptEasyMouseMode = false };
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = new GeneralViewModel();
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.SelectedEasyMouseMode = "Shift";
        await vm.EasyMouseChange;
        vm.EasyMouseNote.ShouldBe("サービスが変更を受け付けませんでした。");

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.SelectedEasyMouseMode.ShouldBe("Enable");
        vm.HasEasyMouseNote.ShouldBeTrue("the refusal stays readable while the mode is the one it kept");
        service.EasyMouseRequests.ShouldBe(["Shift"]);
    }

    [Fact]
    public async Task AModeChangedElsewhere_ClearsTheNoteOfTheLastChange()
    {
        await using var service = new FakeStatusService();
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = new GeneralViewModel();
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedEasyMouseMode = "Disable";
        await vm.EasyMouseChange;
        vm.HasEasyMouseNote.ShouldBeTrue();

        service.State = service.State with { EasyMouseMode = "Enable" };
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.SelectedEasyMouseMode.ShouldBe("Enable");
        vm.HasEasyMouseNote.ShouldBeFalse("a note about Disable next to Enable would be wrong");
    }

    [Theory]
    [InlineData("EasyMouseMode")]
    [InlineData("easymousemode")]
    public async Task ALockedSetting_ShowsTheModeButCannotBeChanged(string lockedKey)
    {
        await using var service = new FakeStatusService(
            FakeStatusService.Snapshot() with { EasyMouseMode = "Shift", LockedSettings = [lockedKey] });
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = new GeneralViewModel();

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.SelectedEasyMouseMode.ShouldBe("Shift");
        vm.IsEasyMouseEditable.ShouldBeFalse();
        vm.EasyMouseNote.ShouldContain("固定");

        vm.SelectedEasyMouseMode = "Enable";
        await vm.EasyMouseChange;
        service.EasyMouseRequests.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOlderService_CannotChangeIt()
    {
        await using var service = new FakeStatusService(
            FakeStatusService.Snapshot() with { EasyMouseMode = null });
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = new GeneralViewModel();

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.SelectedEasyMouseMode.ShouldBeNull();
        vm.IsEasyMouseEditable.ShouldBeFalse();
        vm.EasyMouseNote.ShouldContain("サービスを更新");
    }

    [Fact]
    public async Task AModeThisAppDoesNotKnow_CannotBeChanged()
    {
        await using var service = new FakeStatusService(
            FakeStatusService.Snapshot() with { EasyMouseMode = "Hover" });
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = new GeneralViewModel();

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.SelectedEasyMouseMode.ShouldBeNull();
        vm.IsEasyMouseEditable.ShouldBeFalse();
        vm.EasyMouseNote.ShouldContain("アプリを更新");
    }

    [Fact]
    public async Task ServiceGoesAway_DisablesTheChoice()
    {
        var service = new FakeStatusService();
        using var _pipe = ServiceConnection.UsePipe(service.Pipe);
        var vm = new GeneralViewModel();
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.IsEasyMouseEditable.ShouldBeTrue();

        await service.DisposeAsync();
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.IsEasyMouseEditable.ShouldBeFalse();
        vm.SelectedEasyMouseMode.ShouldBeNull("a mode shown next to 'cannot connect' looks current but is not");
    }
}
