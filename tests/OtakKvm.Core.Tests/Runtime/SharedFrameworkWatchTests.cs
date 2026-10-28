using OtakKvm.Core.Runtime;

namespace OtakKvm.Core.Tests.Runtime;

/// <summary>
/// When the .NET runtime a process runs on counts as uninstalled (#67): a
/// framework's deps.json that existed at start is gone; an installer that
/// still runs defers the verdict; a restart is only due when another release
/// of the same major version is installed.
/// </summary>
public sealed class SharedFrameworkWatchTests : IDisposable
{
    private const string NetCore = "Microsoft.NETCore.App";
    private const string Desktop = "Microsoft.WindowsDesktop.App";

    private readonly string _shared = Path.Combine(Path.GetTempPath(), "otak-kvm-fx-" + Guid.NewGuid().ToString("N"), "shared");
    private bool _installerRunning;
    private int _installerQueries;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(_shared)!, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left in the temp folder; not part of what is tested.
        }
    }

    [Fact]
    public void Check_IsInstalled_WhileTheDepsFileIsThere()
    {
        var watch = Watch(Install(NetCore, "10.0.13"));

        watch.Check().ShouldBe(new SharedFrameworkCheck(SharedFrameworkState.Installed, null));
        _installerQueries.ShouldBe(0, "the installer is only asked about once something is gone");
    }

    [Fact]
    public void Check_IsReplaced_WhenAnotherReleaseOfTheSameMajorIsInstalled()
    {
        var watch = Watch(Install(NetCore, "10.0.13"));
        Install(NetCore, "10.0.14");

        Uninstall(NetCore, "10.0.13");

        watch.Check().ShouldBe(new SharedFrameworkCheck(SharedFrameworkState.Replaced, NetCore + " 10.0.13"));
    }

    [Fact]
    public void Check_IsReplaced_ByAnOlderPatchThatIsStillInstalled()
    {
        // Minor roll-forward starts the app on the latest patch left.
        var watch = Watch(Install(NetCore, "10.0.13"));
        Install(NetCore, "10.0.11");

        Uninstall(NetCore, "10.0.13");

        watch.Check().State.ShouldBe(SharedFrameworkState.Replaced);
    }

    [Fact]
    public void Check_WaitsForTheInstaller_EvenWithAReplacement()
    {
        var watch = Watch(Install(NetCore, "10.0.13"));
        Install(NetCore, "10.0.14");
        Uninstall(NetCore, "10.0.13");
        _installerRunning = true;

        watch.Check().ShouldBe(new SharedFrameworkCheck(SharedFrameworkState.RemovalInProgress, NetCore + " 10.0.13"));

        _installerRunning = false;
        watch.Check().State.ShouldBe(SharedFrameworkState.Replaced);
    }

    [Fact]
    public void Check_IsInstalledAgain_AfterTheUninstallRolledBack()
    {
        var deps = Install(NetCore, "10.0.13");
        var watch = Watch(deps);
        Install(NetCore, "10.0.14");
        var saved = deps + ".rollback";
        File.Move(deps, saved);
        _installerRunning = true;
        watch.Check().State.ShouldBe(SharedFrameworkState.RemovalInProgress);

        File.Move(saved, deps);
        _installerRunning = false;

        watch.Check().State.ShouldBe(SharedFrameworkState.Installed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("11.0.0")]
    [InlineData("9.0.22")]
    [InlineData("10.0.15-preview.1.25500.1")]
    [InlineData("not-a-version")]
    public void Check_HasNoReplacement_WithoutAnotherReleaseOfTheSameMajor(string? other)
    {
        var watch = Watch(Install(NetCore, "10.0.13"));
        if (other is not null)
        {
            Install(NetCore, other);
        }

        Uninstall(NetCore, "10.0.13");

        watch.Check().ShouldBe(new SharedFrameworkCheck(SharedFrameworkState.RemovedWithoutReplacement, NetCore + " 10.0.13"));
    }

    [Fact]
    public void Check_HasNoReplacement_InAFolderWhoseDepsFileIsGone()
    {
        // Another uninstall half done: the folder is there, the framework is not.
        var watch = Watch(Install(NetCore, "10.0.13"));
        Install(NetCore, "10.0.14");
        Uninstall(NetCore, "10.0.14");

        Uninstall(NetCore, "10.0.13");

        watch.Check().State.ShouldBe(SharedFrameworkState.RemovedWithoutReplacement);
    }

    [Fact]
    public void Check_HasNoReplacement_WhenTheWholeFrameworkFolderIsGone()
    {
        var watch = Watch(Install(NetCore, "10.0.13"));

        Directory.Delete(Path.Combine(_shared, NetCore), recursive: true);

        watch.Check().State.ShouldBe(SharedFrameworkState.RemovedWithoutReplacement);
    }

    [Fact]
    public void Check_IsReplaced_WhenTheRemovedOneWasAPrerelease()
    {
        var watch = Watch(Install(NetCore, "10.0.0-rc.1.25451.107"));
        Install(NetCore, "10.0.14");

        Uninstall(NetCore, "10.0.0-rc.1.25451.107");

        watch.Check().State.ShouldBe(SharedFrameworkState.Replaced);
    }

    [Fact]
    public void Check_NamesTheFrameworkWithoutAReplacement_WhenSeveralAreGone()
    {
        // A new process needs every framework: one left without a release of
        // its major keeps this process where it is.
        var watch = Watch(Install(NetCore, "10.0.13"), Install(Desktop, "10.0.13"));
        Uninstall(NetCore, "10.0.13");
        Uninstall(Desktop, "10.0.13");

        watch.Check().ShouldBe(
            new SharedFrameworkCheck(SharedFrameworkState.RemovedWithoutReplacement, NetCore + " 10.0.13"),
            "the first one in the order the host listed them");

        Install(NetCore, "10.0.14");
        watch.Check().ShouldBe(new SharedFrameworkCheck(SharedFrameworkState.RemovedWithoutReplacement, Desktop + " 10.0.13"));

        Install(Desktop, "10.0.14");
        watch.Check().ShouldBe(new SharedFrameworkCheck(SharedFrameworkState.Replaced, NetCore + " 10.0.13"));
    }

    [Fact]
    public void Watch_LeavesOutWhatWasNotThereOrIsNotASharedFramework()
    {
        var installed = Install(NetCore, "10.0.13");
        var neverInstalled = Path.Combine(_shared, Desktop, "10.0.13", Desktop + ".deps.json");
        var app = Path.Combine(Path.GetDirectoryName(_shared)!, "otak-kvm", "App", "otak-kvm.deps.json");
        Directory.CreateDirectory(Path.GetDirectoryName(app)!);
        File.WriteAllText(app, "{}");
        var wrongName = Path.Combine(_shared, NetCore, "10.0.13", "other.deps.json");
        File.WriteAllText(wrongName, "{}");

        var watch = Watch(installed, neverInstalled, app, wrongName, "relative\\" + NetCore + ".deps.json", "", installed);

        watch.Watched.ShouldBe(new[] { NetCore + " 10.0.13" });
        File.Delete(app);
        File.Delete(wrongName);
        watch.Check().State.ShouldBe(SharedFrameworkState.Installed);
    }

    [Fact]
    public void Check_IsAlwaysInstalled_WhenNothingIsWatched()
    {
        // A self-contained publish lists only the app's own deps.json.
        var watch = Watch();

        watch.Watched.ShouldBeEmpty();
        watch.Check().State.ShouldBe(SharedFrameworkState.Installed);
    }

    [Fact]
    public void ForThisProcess_WatchesTheRuntimeTheTestHostRunsOn()
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var expected = $"{NetCore} {Path.GetFileName(runtime)}";

        var watch = SharedFrameworkWatch.ForThisProcess(() => false);

        watch.Watched.ShouldContain(expected);
        watch.Watched.ShouldAllBe(name => name.StartsWith("Microsoft.", StringComparison.Ordinal));
        watch.Check().State.ShouldBe(SharedFrameworkState.Installed);
    }

    private SharedFrameworkWatch Watch(params string[] depsFiles) =>
        new(depsFiles, () =>
        {
            _installerQueries++;
            return _installerRunning;
        });

    private string Install(string name, string version)
    {
        var directory = Path.Combine(_shared, name, version);
        Directory.CreateDirectory(directory);
        var deps = Path.Combine(directory, name + ".deps.json");
        File.WriteAllText(deps, "{}");
        return deps;
    }

    // An uninstall leaves the dlls the running process holds and deletes
    // the rest, the deps.json included.
    private void Uninstall(string name, string version) =>
        File.Delete(Path.Combine(_shared, name, version, name + ".deps.json"));
}
