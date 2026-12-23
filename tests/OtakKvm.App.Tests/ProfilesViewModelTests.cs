using System.Text.Json;
using OtakKvm.App.ViewModels;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.App.Tests;

/// <summary>
/// Behaviour of the Settings (profiles) page against a fake Service on a
/// private pipe: what the page sends, what it refuses to send, and what it
/// keeps on screen. Security codes below are obvious test values.
/// </summary>
public class ProfilesViewModelTests
{
    private const string GoodCode = "test-code-0123456789";   // 20 printable ASCII
    private const string ShortCode = "short-code-12";          // 13 characters, below the 16 minimum

    private static ProfileBody Body(string? self = "office-pc", string? code = GoodCode, int legacy = 15101, int native = 15201) =>
        new(code, "Garage", legacy, native, false, true, self, [], null);

    private static FakeService TwoProfiles()
    {
        var svc = FakeService.Start();
        svc.Profiles["work"] = Body();
        svc.Profiles["home"] = Body(self: "home-pc");
        svc.Active = "work";
        return svc;
    }

    private static async Task<ProfilesViewModel> LoadedAsync()
    {
        var vm = new ProfilesViewModel();
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.IsLoaded.ShouldBeTrue("precondition: the first refresh loads a profile");
        return vm;
    }

    // ------------------------------------------------------------------
    // Loading
    // ------------------------------------------------------------------

    [Fact]
    public async Task Refresh_LoadsTheActiveProfileIntoTheEditor()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));

        var vm = await LoadedAsync();

        vm.EditingProfileName.ShouldBe("work");
        vm.EditSelfNameOverride.ShouldBe("office-pc");
        vm.EditSecurityCode.ShouldBeEmpty("the Service never sends a stored code back");
        vm.EditSecurityCodeStored.ShouldBeTrue();
        vm.SecurityCodePlaceholder.ShouldNotBeNullOrWhiteSpace();
        vm.Profiles.Select(p => p.Name).ShouldBe(["work", "home"], ignoreOrder: true);
        vm.Profiles.Single(p => p.Name == "work").IsActive.ShouldBeTrue();
        vm.Profiles.Single(p => p.Name == "work").IsEditing.ShouldBeTrue();
        vm.Profiles.Single(p => p.Name == "home").IsActive.ShouldBeFalse();
        vm.IsDirty.ShouldBeFalse();
        vm.CanSave.ShouldBeTrue();
        vm.NeedsRestart.ShouldBeFalse();
        vm.HasConnectionError.ShouldBeFalse();
    }

    [Fact]
    public async Task ServiceDown_ShowsAnErrorWithTheReason_NotALoneLoadingState()
    {
        using var _pipe = ServiceConnection.UsePipe($"otak-kvm-test-{Guid.NewGuid():N}");
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = new ProfilesViewModel();
        vm.ShowLoading.ShouldBeTrue("before the first answer the page is loading");

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.HasConnectionError.ShouldBeTrue();
        vm.ConnectionError.ShouldBe(FriendlyError.ServiceUnavailable);
        vm.ShowLoading.ShouldBeFalse("an unreachable Service is an error, not an endless spinner");
        vm.IsLoaded.ShouldBeFalse();
        vm.CanSave.ShouldBeFalse();
        vm.SaveDisabledReason.ShouldNotBeNullOrWhiteSpace();
        vm.Profiles.ShouldBeEmpty();

        await vm.SaveCommand.ExecuteAsync(null);   // must neither throw nor pretend to save
        vm.IsLoaded.ShouldBeFalse();
    }

    [Fact]
    public async Task ConnectionLoss_ClearsTheList_KeepsTheEdits_AndBlocksSave_UntilTheServiceReturns()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.EditSelfNameOverride = "unsaved-name";

        await svc.StopAsync();
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.HasConnectionError.ShouldBeTrue();
        vm.Profiles.ShouldBeEmpty("a list that may no longer be true is not left on screen");
        vm.EditSelfNameOverride.ShouldBe("unsaved-name", "the user's edits are not discarded by a connection error");
        vm.CanSave.ShouldBeFalse();
        vm.SaveDisabledReason.ShouldNotBeNullOrWhiteSpace();

        svc.Resume();
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.HasConnectionError.ShouldBeFalse();
        vm.Profiles.Count.ShouldBe(2);
        vm.EditSelfNameOverride.ShouldBe("unsaved-name");
        vm.CanSave.ShouldBeTrue();
    }

    [Fact]
    public async Task Refresh_WhileTheEditorHasUnsavedChanges_DoesNotOverwriteThem()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        var prompts = new PromptLog(answer: false);
        using var _prompt = UserPrompt.Use(prompts.Handle);
        var vm = await LoadedAsync();
        vm.EditSelfNameOverride = "unsaved-name";
        svc.Profiles["work"] = Body(self: "changed-elsewhere");
        var getsBefore = svc.Count("getProfile");

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.EditSelfNameOverride.ShouldBe("unsaved-name");
        vm.IsDirty.ShouldBeTrue();
        svc.Count("getProfile").ShouldBe(getsBefore, "polling re-reads the list and state, never the profile being edited");
        prompts.Requests.ShouldBeEmpty();
    }

    // ------------------------------------------------------------------
    // Restart notice
    // ------------------------------------------------------------------

    [Fact]
    public async Task RestartNotice_StaysSet_WhenARefreshReportsTheSavedProfileAsActive()   // (FB)
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.EditSelfNameOverride = "kitchen";
        await vm.SaveCommand.ExecuteAsync(null);
        vm.NeedsRestart.ShouldBeTrue("saving the active profile changes nothing until the Service restarts");

        // The poll now sees the saved profile marked active. That says nothing
        // about what the running Service has loaded.
        await vm.RefreshCommand.ExecuteAsync(null);

        svc.Active.ShouldBe("work");
        vm.Profiles.Single(p => p.Name == "work").IsActive.ShouldBeTrue();
        vm.NeedsRestart.ShouldBeTrue("only a restart from this page may clear the notice");
    }

    [Fact]
    public async Task Save_OfTheActiveProfile_SendsTheBodyAndRaisesTheRestartNotice()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.EditSelfNameOverride = "kitchen";
        vm.EditCaptureInput = true;

        await vm.SaveCommand.ExecuteAsync(null);

        svc.Count("saveProfile").ShouldBe(1);
        svc.Count("setActiveProfile").ShouldBe(0, "the user's choice of active profile is left alone");
        svc.LastSavedName.ShouldBe("work");
        svc.LastSavedBody.ShouldNotBeNull();
        svc.LastSavedBody.SelfNameOverride.ShouldBe("kitchen");
        svc.LastSavedBody.CaptureInput.ShouldBeTrue();
        svc.LastSavedBody.LegacySecurityCode.ShouldBeNull();
        svc.LastSavedBody.LegacySecurityCodeSet.ShouldBeTrue("an untouched box keeps the stored code");
        svc.StoredCode("work").ShouldBe(GoodCode);
        vm.NeedsRestart.ShouldBeTrue();
        vm.IsDirty.ShouldBeFalse();
        vm.StatusSeverity.ShouldBe("Success");
    }

    [Fact]
    public async Task Save_OfAnInactiveProfile_DoesNotRaiseTheNotice_AndKeepsTheActiveProfile()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        await vm.EditProfileCommand.ExecuteAsync(vm.Profiles.Single(p => p.Name == "home"));
        vm.EditingProfileName.ShouldBe("home");
        vm.EditSelfNameOverride = "den";

        await vm.SaveCommand.ExecuteAsync(null);

        svc.LastSavedName.ShouldBe("home");
        svc.Active.ShouldBe("work");
        svc.Count("setActiveProfile").ShouldBe(0);
        vm.NeedsRestart.ShouldBeFalse("the running Service does not use that profile at its next start either");
    }

    [Fact]
    public async Task Save_WhenNoProfileIsActive_ActivatesTheSavedProfile()
    {
        await using var svc = FakeService.Start();
        svc.Profiles["work"] = Body();
        svc.Active = null;
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.EditSelfNameOverride = "kitchen";

        await vm.SaveCommand.ExecuteAsync(null);

        svc.Count("setActiveProfile").ShouldBe(1, "otherwise the saved settings would never be loaded");
        svc.Active.ShouldBe("work");
        vm.NeedsRestart.ShouldBeTrue();
    }

    [Fact]
    public async Task Activate_AnotherProfile_CallsTheServiceAndRaisesTheNotice()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.NeedsRestart.ShouldBeFalse();

        await vm.ActivateProfileCommand.ExecuteAsync(vm.Profiles.Single(p => p.Name == "home"));

        svc.Active.ShouldBe("home");
        vm.NeedsRestart.ShouldBeTrue();
        vm.Profiles.Single(p => p.Name == "home").IsActive.ShouldBeTrue();
        vm.Profiles.Single(p => p.Name == "work").IsActive.ShouldBeFalse();
    }

    [Fact]
    public async Task Activate_TheEditedProfileWithUnsavedChanges_IsRefusedWithoutCallingTheService()
    {
        await using var svc = TwoProfiles();
        svc.Active = "home";
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();   // edits "home"
        vm.EditingProfileName.ShouldBe("home");
        await vm.EditProfileCommand.ExecuteAsync(vm.Profiles.Single(p => p.Name == "work"));
        vm.EditSelfNameOverride = "unsaved-name";

        await vm.ActivateProfileCommand.ExecuteAsync(vm.Profiles.Single(p => p.Name == "work"));

        svc.Count("setActiveProfile").ShouldBe(0);
        vm.NeedsRestart.ShouldBeFalse();
        vm.StatusSeverity.ShouldBe("Warning");
    }

    [Fact]
    public async Task Restart_WhenTheUserDeclines_DoesNothing()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        var prompts = new PromptLog(answer: false);
        using var _prompt = UserPrompt.Use(prompts.Handle);
        var vm = await LoadedAsync();
        await vm.ActivateProfileCommand.ExecuteAsync(vm.Profiles.Single(p => p.Name == "home"));

        await vm.RestartServiceCommand.ExecuteAsync(null);

        svc.Count("restartService").ShouldBe(0);
        vm.NeedsRestart.ShouldBeTrue();
        var asked = prompts.Requests.ShouldHaveSingleItem();
        asked.Title.ShouldBe("サービスを再起動");
        asked.IsDestructive.ShouldBeTrue();
    }

    [Fact]
    public async Task Restart_WhenTheServiceComesBack_ClearsTheNotice()
    {
        await using var svc = TwoProfiles();
        svc.OnRestart = () => svc.TakeDownAndResumeLater(downFor: TimeSpan.FromSeconds(3));
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(true));
        var vm = await LoadedAsync();
        await vm.ActivateProfileCommand.ExecuteAsync(vm.Profiles.Single(p => p.Name == "home"));
        vm.NeedsRestart.ShouldBeTrue();

        await vm.RestartServiceCommand.ExecuteAsync(null);

        svc.Count("restartService").ShouldBe(1);
        vm.NeedsRestart.ShouldBeFalse();
        vm.IsRestarting.ShouldBeFalse();
        vm.StatusSeverity.ShouldBe("Success");
        vm.Status.ShouldContain("再起動しました");
        vm.HasConnectionError.ShouldBeFalse();
        vm.Profiles.Count.ShouldBe(2, "the page reloads from the restarted Service");
    }

    [Fact]
    public async Task Restart_WhenTheServiceNeverStops_KeepsTheNotice()
    {
        await using var svc = TwoProfiles();   // restartService is accepted but the fake keeps answering
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(true));
        var vm = await LoadedAsync();
        await vm.ActivateProfileCommand.ExecuteAsync(vm.Profiles.Single(p => p.Name == "home"));

        await vm.RestartServiceCommand.ExecuteAsync(null);

        svc.Count("restartService").ShouldBe(1);
        vm.NeedsRestart.ShouldBeTrue("a restart that did not happen must not clear the notice");
        vm.StatusSeverity.ShouldBe("Warning");
        vm.IsRestarting.ShouldBeFalse();
    }

    // ------------------------------------------------------------------
    // Validation: nothing invalid is ever sent
    // ------------------------------------------------------------------

    [Fact]
    public async Task Save_WithATooShortSecurityCode_IsRejectedBeforeTheServiceIsCalled()   // (FB)
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.EditSecurityCode = ShortCode;

        await vm.SaveCommand.ExecuteAsync(null);

        svc.Count("saveProfile").ShouldBe(0);
        vm.HasValidationErrors.ShouldBeTrue();
        vm.SecurityCodeError.ShouldNotBeNullOrWhiteSpace();
        vm.SecurityCodeError.ShouldContain("16");
        vm.SecurityCodeError.ShouldNotContain(ShortCode, Case.Sensitive);
        vm.Status.ShouldNotContain(ShortCode, Case.Sensitive);
        vm.NeedsRestart.ShouldBeFalse();
    }

    [Theory]
    [InlineData(0, 15201)]
    [InlineData(15101, 0)]
    [InlineData(65536, 15201)]
    [InlineData(15101, -5)]
    public async Task Save_WithAPortOutsideTheValidRange_IsRejectedBeforeTheServiceIsCalled(int legacyPort, int nativePort)   // (FB)
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.EditLegacyListenPort = legacyPort;
        vm.EditNativeListenPort = nativePort;

        await vm.SaveCommand.ExecuteAsync(null);

        svc.Count("saveProfile").ShouldBe(0);
        vm.PortsError.ShouldNotBeNullOrWhiteSpace();
        vm.HasValidationErrors.ShouldBeTrue();
    }

    [Fact]
    public async Task Save_WithADuplicateIpMappingName_ShowsAnErrorInsteadOfThrowing()   // (FB)
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.AddIpMappingRowCommand.Execute(null);
        vm.AddIpMappingRowCommand.Execute(null);
        vm.EditIpMappings[0].MachineName = "pc-a";
        vm.EditIpMappings[0].IpAddress = "192.168.0.5";
        vm.EditIpMappings[1].MachineName = "pc-a";
        vm.EditIpMappings[1].IpAddress = "192.168.0.6";

        await vm.SaveCommand.ExecuteAsync(null);

        svc.Count("saveProfile").ShouldBe(0);
        vm.MappingsError.ShouldContain("pc-a");
        vm.HasValidationErrors.ShouldBeTrue();
    }

    [Fact]
    public async Task Save_WithABlankOutboundHost_IsRejectedBeforeTheServiceIsCalled()   // (FB)
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.AddPeerRowCommand.Execute(null);   // a new row has no host

        await vm.SaveCommand.ExecuteAsync(null);

        svc.Count("saveProfile").ShouldBe(0);
        vm.PeersError.ShouldContain("ホスト");
        vm.HasValidationErrors.ShouldBeTrue();
    }

    [Fact]
    public async Task Save_AfterTheErrorsAreFixed_GoesThrough()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.EditSecurityCode = ShortCode;
        await vm.SaveCommand.ExecuteAsync(null);
        svc.Count("saveProfile").ShouldBe(0);

        vm.EditSecurityCode = GoodCode + "x";
        vm.SecurityCodeError.ShouldBeEmpty("the message follows the edit once it has been shown");
        await vm.SaveCommand.ExecuteAsync(null);

        svc.Count("saveProfile").ShouldBe(1);
        vm.HasValidationErrors.ShouldBeFalse();
    }

    [Fact]
    public async Task Save_AfterForgettingTheStoredCode_ClearsIt()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();

        vm.ForgetStoredSecurityCodeCommand.Execute(null);
        vm.IsDirty.ShouldBeTrue();
        await vm.SaveCommand.ExecuteAsync(null);

        svc.Count("saveProfile").ShouldBe(1);
        svc.LastSavedBody!.LegacySecurityCode.ShouldBeNull();
        svc.LastSavedBody.LegacySecurityCodeSet.ShouldBeFalse("an empty code means the MWB listener is off");
        svc.StoredCode("work").ShouldBeNull();
    }

    [Fact]
    public async Task Save_WithANewCode_ReplacesTheStoredOne()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.EditSecurityCode = "another-code-0123456789";

        await vm.SaveCommand.ExecuteAsync(null);

        svc.LastSavedBody!.LegacySecurityCode.ShouldBe("another-code-0123456789");
        svc.StoredCode("work").ShouldBe("another-code-0123456789");
    }

    [Fact]
    public async Task PeerRow_WithAStoredCode_KeepsIt_UntilItsHostOrPortChanges()
    {
        await using var svc = TwoProfiles();
        svc.Profiles["work"] = Body(code: null) with
        {
            OutboundLegacyPeers = [new ProfileOutboundPeer("Peer-A.example", 15101, null, "peer-code-0123456789", null)],
        };
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();

        var row = vm.EditPeers.ShouldHaveSingleItem();
        row.SecurityCode.ShouldBeEmpty();
        row.HasStoredCode.ShouldBeTrue();
        row.Host = "peer-a.example";   // case only: the same DNS name
        await vm.SaveCommand.ExecuteAsync(null);

        svc.LastSavedBody!.OutboundLegacyPeers.ShouldHaveSingleItem().SecurityCodeSet.ShouldBeTrue();
        svc.Profiles["work"].OutboundLegacyPeers.Single().SecurityCode.ShouldBe("peer-code-0123456789");

        vm.EditPeers.Single().PortText = "16101";
        var savesBefore = svc.Count("saveProfile");
        await vm.SaveCommand.ExecuteAsync(null);

        svc.Count("saveProfile").ShouldBe(savesBefore, "a moved peer without any code would be skipped by the Service");
        vm.PeersError.ShouldContain("保存済み");
    }

    [Fact]
    public async Task LockedSettings_FromTheService_AreShown()
    {
        await using var svc = TwoProfiles();
        svc.LockedSettings = ["LegacyListenPort", "SameSubnetOnly"];
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));

        var vm = await LoadedAsync();

        vm.HasLockedSettings.ShouldBeTrue();
        vm.LockedSettingsNotice.ShouldContain("LegacyListenPort");
        vm.LockedSettingsNotice.ShouldContain("SameSubnetOnly");
    }

    [Fact]
    public void DescribeLockedSettings_NoneIsEmpty()
    {
        ProfilesViewModel.DescribeLockedSettings(null).ShouldBeEmpty();
        ProfilesViewModel.DescribeLockedSettings([]).ShouldBeEmpty();
    }

    [Fact]
    public async Task Save_SendsOutboundPeersAndMappingsInTheBody()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.AddPeerRowCommand.Execute(null);
        vm.EditPeers[0].Host = " 192.168.0.20 ";
        vm.EditPeers[0].PortText = "15111";
        vm.AddIpMappingRowCommand.Execute(null);
        vm.EditIpMappings[0].MachineName = "pc-a";
        vm.EditIpMappings[0].IpAddress = "192.168.0.5";

        await vm.SaveCommand.ExecuteAsync(null);

        var body = svc.LastSavedBody.ShouldNotBeNull();
        var peer = body.OutboundLegacyPeers.ShouldHaveSingleItem();
        peer.Host.ShouldBe("192.168.0.20");
        peer.Port.ShouldBe(15111);
        peer.Compat.ShouldBeNull();
        peer.SecurityCode.ShouldBeNull();
        var mappings = body.IpMappings.ShouldNotBeNull();
        mappings.Count.ShouldBe(1);
        mappings["pc-a"].ShouldBe("192.168.0.5");
    }

    [Fact]
    public async Task Save_OfAnOutboundPeerWithoutAnyCode_IsRejected_WhenThereIsNoSharedCode()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.ForgetStoredSecurityCodeCommand.Execute(null);
        vm.AddPeerRowCommand.Execute(null);
        vm.EditPeers[0].Host = "192.168.0.20";

        await vm.SaveCommand.ExecuteAsync(null);

        svc.Count("saveProfile").ShouldBe(0, "the Service would silently skip a peer that has no code");
        vm.PeersError.ShouldContain("セキュリティコード");
    }

    // ------------------------------------------------------------------
    // Confirmations
    // ------------------------------------------------------------------

    [Fact]
    public async Task Reload_WhileDirty_AndTheUserDeclines_KeepsTheEditsAndDoesNotReload()   // (FB)
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        var prompts = new PromptLog(answer: false);
        using var _prompt = UserPrompt.Use(prompts.Handle);
        var vm = await LoadedAsync();
        vm.EditSelfNameOverride = "unsaved-name";
        var getsBefore = svc.Count("getProfile");

        await vm.ReloadCommand.ExecuteAsync(null);

        svc.Count("getProfile").ShouldBe(getsBefore);
        vm.EditSelfNameOverride.ShouldBe("unsaved-name");
        vm.IsDirty.ShouldBeTrue();
        var asked = prompts.Requests.ShouldHaveSingleItem();
        asked.Title.ShouldBe("変更を破棄");
        asked.IsDestructive.ShouldBeTrue();
    }

    [Fact]
    public async Task Reload_WhileDirty_AndTheUserConfirms_RestoresTheSavedValues()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(true));
        var vm = await LoadedAsync();
        vm.EditSelfNameOverride = "unsaved-name";
        var getsBefore = svc.Count("getProfile");

        await vm.ReloadCommand.ExecuteAsync(null);

        svc.Count("getProfile").ShouldBe(getsBefore + 1);
        vm.EditSelfNameOverride.ShouldBe("office-pc");
        vm.IsDirty.ShouldBeFalse();
    }

    [Fact]
    public async Task Reload_WithoutUnsavedChanges_DoesNotAsk()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        var prompts = new PromptLog(answer: false);
        using var _prompt = UserPrompt.Use(prompts.Handle);
        var vm = await LoadedAsync();
        var getsBefore = svc.Count("getProfile");

        await vm.ReloadCommand.ExecuteAsync(null);

        prompts.Requests.ShouldBeEmpty();
        svc.Count("getProfile").ShouldBe(getsBefore + 1);
    }

    [Fact]
    public async Task SwitchProfile_WhileDirty_AndTheUserDeclines_StaysOnTheCurrentProfile()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        var prompts = new PromptLog(answer: false);
        using var _prompt = UserPrompt.Use(prompts.Handle);
        var vm = await LoadedAsync();
        vm.EditSelfNameOverride = "unsaved-name";
        var getsBefore = svc.Count("getProfile");

        await vm.EditProfileCommand.ExecuteAsync(vm.Profiles.Single(p => p.Name == "home"));

        vm.EditingProfileName.ShouldBe("work");
        vm.EditSelfNameOverride.ShouldBe("unsaved-name");
        svc.Count("getProfile").ShouldBe(getsBefore);
        prompts.Requests.ShouldHaveSingleItem().IsDestructive.ShouldBeTrue();
    }

    [Fact]
    public async Task SwitchProfile_WithoutUnsavedChanges_LoadsTheOtherProfile()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        var prompts = new PromptLog(answer: false);
        using var _prompt = UserPrompt.Use(prompts.Handle);
        var vm = await LoadedAsync();

        await vm.EditProfileCommand.ExecuteAsync(vm.Profiles.Single(p => p.Name == "home"));

        prompts.Requests.ShouldBeEmpty();
        vm.EditingProfileName.ShouldBe("home");
        vm.EditSelfNameOverride.ShouldBe("home-pc");
        vm.Profiles.Single(p => p.Name == "home").IsEditing.ShouldBeTrue();
        vm.Profiles.Single(p => p.Name == "work").IsEditing.ShouldBeFalse();
    }

    [Fact]
    public async Task Delete_WhenTheUserDeclines_DoesNotCallTheService()   // (FB)
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        var prompts = new PromptLog(answer: false);
        using var _prompt = UserPrompt.Use(prompts.Handle);
        var vm = await LoadedAsync();

        await vm.DeleteProfileCommand.ExecuteAsync(vm.Profiles.Single(p => p.Name == "home"));

        svc.Count("deleteProfile").ShouldBe(0);
        vm.Profiles.Select(p => p.Name).ShouldContain("home");
        var asked = prompts.Requests.ShouldHaveSingleItem();
        asked.Title.ShouldBe("プロファイルを削除");
        asked.Message.ShouldContain("home");
        asked.IsDestructive.ShouldBeTrue();
    }

    [Fact]
    public async Task Delete_WhenConfirmed_RemovesTheProfile()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(true));
        var vm = await LoadedAsync();

        await vm.DeleteProfileCommand.ExecuteAsync(vm.Profiles.Single(p => p.Name == "home"));

        svc.Count("deleteProfile").ShouldBe(1);
        svc.Profiles.ContainsKey("home").ShouldBeFalse();
        vm.Profiles.Select(p => p.Name).ShouldBe(["work"]);
        vm.EditingProfileName.ShouldBe("work", "deleting another profile leaves the editor alone");
        vm.NeedsRestart.ShouldBeFalse();
    }

    [Fact]
    public async Task Delete_OfTheActiveEditedProfile_WarnsInThePrompt_RaisesTheNotice_AndLoadsAnotherProfile()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        var prompts = new PromptLog(answer: true);
        using var _prompt = UserPrompt.Use(prompts.Handle);
        var vm = await LoadedAsync();
        vm.EditSelfNameOverride = "unsaved-name";

        await vm.DeleteProfileCommand.ExecuteAsync(vm.Profiles.Single(p => p.Name == "work"));

        var asked = prompts.Requests.ShouldHaveSingleItem();
        asked.Message.ShouldContain("使用中");
        asked.Message.ShouldContain("未保存");
        vm.NeedsRestart.ShouldBeTrue("the next start no longer uses the deleted profile");
        vm.EditingProfileName.ShouldBe("home");
        vm.IsDirty.ShouldBeFalse();
    }

    // ------------------------------------------------------------------
    // New profiles
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("bad name!")]
    [InlineData("")]
    [InlineData("WORK")]   // names collide case-insensitively on disk
    [InlineData("this-name-is-far-too-long-to-be-valid")]
    public async Task Create_WithAnInvalidOrDuplicateName_ShowsAnErrorAndChangesNothing(string name)
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.NewProfileName = name;

        await vm.CreateProfileCommand.ExecuteAsync(null);

        vm.NewProfileNameError.ShouldNotBeNullOrWhiteSpace();
        vm.EditingProfileName.ShouldBe("work");
        vm.IsNewProfile.ShouldBeFalse();
    }

    [Fact]
    public async Task Create_WithAValidName_OpensAnUnsavedProfile_ThatIsOnlySentOnSave()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(false));
        var vm = await LoadedAsync();
        vm.NewProfileName = "office";

        await vm.CreateProfileCommand.ExecuteAsync(null);

        vm.EditingProfileName.ShouldBe("office");
        vm.IsNewProfile.ShouldBeTrue();
        vm.IsDirty.ShouldBeFalse();
        vm.NewProfileName.ShouldBeEmpty();
        svc.Count("saveProfile").ShouldBe(0, "nothing is stored until the user saves");

        await vm.SaveCommand.ExecuteAsync(null);

        svc.LastSavedName.ShouldBe("office");
        vm.IsNewProfile.ShouldBeFalse();
        vm.Profiles.Select(p => p.Name).ShouldContain("office");
        vm.NeedsRestart.ShouldBeFalse("work stays the profile the Service loads");
    }

    [Fact]
    public async Task Create_WhileTheServiceIsAway_NeverOverwritesAStoredProfileOfThatName()
    {
        await using var svc = TwoProfiles();
        using var _pipe = ServiceConnection.UsePipe(svc.PipeName);
        using var _prompt = UserPrompt.Use(_ => Task.FromResult(true));
        var vm = await LoadedAsync();
        var stored = svc.Profiles["home"];
        await svc.StopAsync();
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.NewProfileName = "HOME";   // the emptied list cannot tell that it exists
        await vm.CreateProfileCommand.ExecuteAsync(null);
        svc.Resume();
        await vm.RefreshCommand.ExecuteAsync(null);

        await vm.SaveCommand.ExecuteAsync(null);

        svc.Count("saveProfile").ShouldBe(0);
        svc.Profiles["home"].ShouldBe(stored);
        vm.StatusSeverity.ShouldBe("Error");
        vm.Status.ShouldContain("既にある");
        vm.IsNewProfile.ShouldBeTrue("the user's edit stays, unsaved");
    }

    // ------------------------------------------------------------------
    // Test doubles
    // ------------------------------------------------------------------

    private sealed class PromptLog(bool answer)
    {
        public List<PromptRequest> Requests { get; } = [];

        public Task<bool> Handle(PromptRequest request)
        {
            Requests.Add(request);
            return Task.FromResult(answer);
        }
    }

    /// <summary>The profile and state methods of the Service, on a private pipe.</summary>
    private sealed class FakeService : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        private readonly object _gate = new();
        private readonly List<string> _calls = [];
        private NdjsonRpcServer? _server;

        public string PipeName { get; } = $"otak-kvm-test-{Guid.NewGuid():N}";

        public Dictionary<string, ProfileBody> Profiles { get; } = new(StringComparer.Ordinal);

        public string? Active { get; set; }

        public string? LastSavedName { get; private set; }

        public ProfileBody? LastSavedBody { get; private set; }

        /// <summary>What <c>getState</c> reports as fixed by environment / command line.</summary>
        public IReadOnlyList<string>? LockedSettings { get; set; }

        /// <summary>The shared code the fake holds for <paramref name="name"/> (never sent to the App).</summary>
        public string? StoredCode(string name) => Profiles[name].LegacySecurityCode;

        /// <summary>Runs when <c>restartService</c> is called; null = the fake just keeps answering.</summary>
        public Action? OnRestart { get; set; }

        public static FakeService Start()
        {
            var svc = new FakeService();
            svc.Resume();
            return svc;
        }

        public int Count(string method)
        {
            lock (_gate)
            {
                return _calls.Count(c => c == method);
            }
        }

        public void Resume()
        {
            var server = new NdjsonRpcServer(PipeName);
            Register(server);
            server.Start();
            _server = server;
            TestPipe.WaitUntilListening(PipeName);
        }

        public async Task StopAsync()
        {
            var server = Interlocked.Exchange(ref _server, null);
            if (server is not null)
            {
                await server.DisposeAsync();
            }
        }

        /// <summary>Stop shortly after the restart request returns, come back after <paramref name="downFor"/>.</summary>
        public void TakeDownAndResumeLater(TimeSpan downFor) =>
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200));
                await StopAsync();
                await Task.Delay(downFor);
                Resume();
            });

        public async ValueTask DisposeAsync() => await StopAsync();

        private T Track<T>(string method, Func<T> body)
        {
            lock (_gate)
            {
                _calls.Add(method);
                return body();
            }
        }

        private static string? NameOf(JsonElement? p) =>
            p is { ValueKind: JsonValueKind.Object } o
                && o.TryGetProperty("name", out var n)
                && n.ValueKind == JsonValueKind.String
                    ? n.GetString()
                    : null;

        /// <summary>As the Service: codes become "is set" flags.</summary>
        private static ProfileBody Redact(ProfileBody stored) => stored with
        {
            LegacySecurityCode = null,
            LegacySecurityCodeSet = !string.IsNullOrEmpty(stored.LegacySecurityCode),
            OutboundLegacyPeers = [.. stored.OutboundLegacyPeers.Select(e => e with
            {
                SecurityCode = null,
                SecurityCodeSet = !string.IsNullOrEmpty(e.SecurityCode),
            })],
        };

        /// <summary>As the Service: a null code with its flag set keeps the stored one.</summary>
        private static ProfileBody Merge(ProfileBody sent, ProfileBody? stored) => sent with
        {
            LegacySecurityCode = sent.LegacySecurityCode
                ?? (sent.LegacySecurityCodeSet ? stored?.LegacySecurityCode : null),
            LegacySecurityCodeSet = false,
            OutboundLegacyPeers = [.. sent.OutboundLegacyPeers.Select(e => e with
            {
                SecurityCode = e.SecurityCode ?? (e.SecurityCodeSet
                    ? stored?.OutboundLegacyPeers.FirstOrDefault(o =>
                        string.Equals(o.Host, e.Host, StringComparison.OrdinalIgnoreCase) && o.Port == e.Port)?.SecurityCode
                    : null),
                SecurityCodeSet = false,
            })],
        };

        private void Register(NdjsonRpcServer server)
        {
            server.RegisterMethod<string>("ping", (_, _) => Task.FromResult("pong"));

            server.RegisterMethod<ServiceStatusSnapshot>("getState", (_, _) =>
                Task.FromResult(Track("getState", () =>
                    new ServiceStatusSnapshot(1, "TEST-PC", null, null, null, false, [], ActiveProfile: Active,
                        LockedSettings: LockedSettings))));

            server.RegisterMethod<IReadOnlyList<ProfileSummary>>("listProfiles", (_, _) =>
                Task.FromResult(Track<IReadOnlyList<ProfileSummary>>("listProfiles", () =>
                    [.. Profiles.Select(kv => new ProfileSummary(
                        kv.Key, kv.Key == Active, kv.Value.OutboundLegacyPeers.Count, kv.Value.LegacyCompat))])));

            server.RegisterMethod<ProfileBody?>("getProfile", (p, _) =>
                Task.FromResult(Track("getProfile", () =>
                    Profiles.GetValueOrDefault(NameOf(p) ?? string.Empty) is { } stored ? Redact(stored) : null)));

            server.RegisterMethod<bool>("saveProfile", (p, _) =>
                Task.FromResult(Track("saveProfile", () =>
                {
                    var name = NameOf(p)!;
                    var body = p!.Value.GetProperty("body").Deserialize<ProfileBody>(Web)!;
                    Profiles[name] = Merge(body, Profiles.GetValueOrDefault(name));
                    LastSavedName = name;
                    LastSavedBody = body;
                    return true;
                })));

            server.RegisterMethod<bool>("deleteProfile", (p, _) =>
                Task.FromResult(Track("deleteProfile", () =>
                {
                    var name = NameOf(p) ?? string.Empty;
                    if (Active == name)
                    {
                        Active = null;
                    }

                    return Profiles.Remove(name);
                })));

            server.RegisterMethod<bool>("setActiveProfile", (p, _) =>
                Task.FromResult(Track("setActiveProfile", () =>
                {
                    Active = NameOf(p);
                    return true;
                })));

            server.RegisterMethod<bool>("restartService", (_, _) =>
                Task.FromResult(Track("restartService", () =>
                {
                    OnRestart?.Invoke();
                    return true;
                })));
        }
    }
}
