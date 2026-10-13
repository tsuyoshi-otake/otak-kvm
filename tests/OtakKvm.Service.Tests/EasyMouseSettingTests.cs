using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.State;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The Easy Mouse mode (#48): one owner, chosen from the lock, the saved
/// file and the configuration in that order, changed by the App or by the
/// hotkey as MWB does, saved for the next start, and never stopped by a bad
/// or unwritable file.
/// </summary>
public sealed class EasyMouseSettingTests : IDisposable
{
    private readonly string _root;
    private readonly string _path;
    private readonly DiagnosticLogCapture<EasyMouseSettingTests> _log = new();

    public EasyMouseSettingTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "otak-kvm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _path = Path.Combine(_root, "easy-mouse.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private EasyMouseSetting Create(EasyMouseMode configured, bool locked = false, string? path = null) =>
        new(configured, locked, _log, path ?? _path);

    private CapturedLogEntry Single(EventId id) => _log.WithId(id.Id).ShouldHaveSingleItem();

    [Fact]
    public void NoSavedFile_UsesTheConfiguredMode()
    {
        var setting = Create(EasyMouseMode.Ctrl);

        setting.Mode.ShouldBe(EasyMouseMode.Ctrl);
        File.Exists(_path).ShouldBeFalse("starting does not write the file");
        var start = Single(KvmLogEvents.EasyMouseMode);
        start.Level.ShouldBe(LogLevel.Information);
        start.Prop<EasyMouseMode>("Mode").ShouldBe(EasyMouseMode.Ctrl);
        start.Prop<string>("Source").ShouldBe("Configured");
        _log.WithId(KvmLogEvents.EasyMouseStoreFailed.Id).ShouldBeEmpty("a missing file is not a failure");
    }

    [Fact]
    public void ASavedMode_BeatsTheConfiguredMode()
    {
        File.WriteAllText(_path, """{"Mode":"Shift"}""");

        var setting = Create(EasyMouseMode.Enable);

        setting.Mode.ShouldBe(EasyMouseMode.Shift);
        Single(KvmLogEvents.EasyMouseMode).Prop<string>("Source").ShouldBe("Saved");
    }

    [Fact]
    public void Locked_UsesTheConfiguredMode_RefusesEveryChange_AndWritesNothing()
    {
        File.WriteAllText(_path, """{"Mode":"Shift"}""");

        var setting = Create(EasyMouseMode.Enable, locked: true);

        setting.IsLocked.ShouldBeTrue();
        setting.Mode.ShouldBe(EasyMouseMode.Enable, "a lock beats the saved mode");
        Single(KvmLogEvents.EasyMouseMode).Prop<string>("Source").ShouldBe("Locked");

        setting.SetFromApp("Ctrl").ShouldBeFalse();
        setting.ToggleFromHotkey().ShouldBe(EasyMouseMode.Enable);

        setting.Mode.ShouldBe(EasyMouseMode.Enable);
        File.ReadAllText(_path).ShouldBe("""{"Mode":"Shift"}""", "a locked setting never writes the file");
        var refusals = _log.WithId(KvmLogEvents.EasyMouseChangeRefused.Id);
        refusals.Select(r => r.Prop<string>("Source")).ShouldBe(["App", "Hotkey"]);
        refusals.ShouldAllBe(r => (string)r.Properties["Reason"]! == "Locked");
        _log.WithId(KvmLogEvents.EasyMouseModeChanged.Id).ShouldBeEmpty();
    }

    [Fact]
    public void AnAppChange_AppliesAtOnce_AndANewInstanceReadsItBack()
    {
        var setting = Create(EasyMouseMode.Enable);

        setting.SetFromApp("ctrl").ShouldBeTrue();

        setting.Mode.ShouldBe(EasyMouseMode.Ctrl);
        var changed = Single(KvmLogEvents.EasyMouseModeChanged);
        changed.Prop<EasyMouseMode>("Previous").ShouldBe(EasyMouseMode.Enable);
        changed.Prop<EasyMouseMode>("Mode").ShouldBe(EasyMouseMode.Ctrl);
        changed.Prop<string>("Source").ShouldBe("App");

        var restarted = Create(EasyMouseMode.Enable);
        restarted.Mode.ShouldBe(EasyMouseMode.Ctrl);
    }

    [Fact]
    public void AnAppChangeToTheSameMode_IsSavedWithoutAChangeEvent()
    {
        var setting = Create(EasyMouseMode.Shift);

        setting.SetFromApp("Shift").ShouldBeTrue();

        File.Exists(_path).ShouldBeTrue("picking the shown mode saves it, so a later appsettings change does not replace it");
        _log.WithId(KvmLogEvents.EasyMouseModeChanged.Id).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"Mode":"Hover"}""")]
    [InlineData("""{"Mode":"1"}""")]
    [InlineData("""{"Mode":2}""")]
    public void AnUnusableFile_FallsBackToTheConfiguredMode_WithAWarning(string content)
    {
        File.WriteAllText(_path, content);

        var setting = Create(EasyMouseMode.Ctrl);

        setting.Mode.ShouldBe(EasyMouseMode.Ctrl);
        Single(KvmLogEvents.EasyMouseMode).Prop<string>("Source").ShouldBe("Configured");
        var failed = Single(KvmLogEvents.EasyMouseStoreFailed);
        failed.Level.ShouldBe(LogLevel.Warning);
        failed.Prop<string>("Operation").ShouldBe("Read");
        failed.Exception.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("Hover")]
    [InlineData("1")]
    [InlineData("")]
    [InlineData(null)]
    public void AnUnknownModeFromTheApp_IsRefused(string? mode)
    {
        var setting = Create(EasyMouseMode.Enable);

        setting.SetFromApp(mode).ShouldBeFalse();

        setting.Mode.ShouldBe(EasyMouseMode.Enable);
        File.Exists(_path).ShouldBeFalse();
        var refused = Single(KvmLogEvents.EasyMouseChangeRefused);
        refused.Prop<string>("Reason").ShouldBe("UnknownMode");
        refused.Prop<string>("Source").ShouldBe("App");
    }

    [Fact]
    public async Task TheHotkey_SwitchesBetweenEnableAndDisable_AndSavesIt()
    {
        var setting = Create(EasyMouseMode.Enable);

        setting.ToggleFromHotkey().ShouldBe(EasyMouseMode.Disable);
        setting.Mode.ShouldBe(EasyMouseMode.Disable, "the mode applies before the file is written");
        await setting.WhenHotkeySaved();
        Create(EasyMouseMode.Enable).Mode.ShouldBe(EasyMouseMode.Disable);

        setting.ToggleFromHotkey().ShouldBe(EasyMouseMode.Enable);
        await setting.WhenHotkeySaved();
        Create(EasyMouseMode.Disable).Mode.ShouldBe(EasyMouseMode.Enable);

        _log.WithId(KvmLogEvents.EasyMouseModeChanged.Id)
            .ShouldAllBe(e => (string)e.Properties["Source"]! == "Hotkey");
        _log.WithId(KvmLogEvents.EasyMouseModeChanged.Id).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(EasyMouseMode.Ctrl)]
    [InlineData(EasyMouseMode.Shift)]
    public async Task TheHotkey_LeavesCtrlAndShiftAsTheyAre(EasyMouseMode mode)
    {
        var setting = Create(mode);

        setting.ToggleFromHotkey().ShouldBe(mode);
        await setting.WhenHotkeySaved();

        setting.Mode.ShouldBe(mode);
        File.Exists(_path).ShouldBeFalse();
        Single(KvmLogEvents.EasyMouseChangeRefused).Prop<string>("Reason").ShouldBe("HotkeyNeedsEnableOrDisable");
        _log.WithId(KvmLogEvents.EasyMouseModeChanged.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task AHotkeySaveThatRunsAfterAnAppChange_KeepsTheLatestMode()
    {
        var setting = Create(EasyMouseMode.Enable);

        setting.ToggleFromHotkey();
        setting.SetFromApp("Shift").ShouldBeTrue();
        await setting.WhenHotkeySaved();

        Create(EasyMouseMode.Enable).Mode.ShouldBe(EasyMouseMode.Shift);
    }

    [Fact]
    public void AFailedWrite_KeepsTheModeInMemory_WithAWarning()
    {
        // A file where the folder should be: the folder cannot be created.
        var blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, string.Empty);
        var setting = Create(EasyMouseMode.Enable, path: Path.Combine(blocker, "easy-mouse.json"));

        setting.SetFromApp("Shift").ShouldBeTrue();

        setting.Mode.ShouldBe(EasyMouseMode.Shift);
        var failed = Single(KvmLogEvents.EasyMouseStoreFailed);
        failed.Level.ShouldBe(LogLevel.Warning);
        failed.Prop<string>("Operation").ShouldBe("Write");
    }

    [Fact]
    public void DefaultPath_IsInTheServiceDataFolder()
    {
        EasyMouseSetting.DefaultPath.ShouldEndWith(Path.Combine("otak-kvm", "easy-mouse.json"));
    }
}
