using OtakKvm.Core.Runtime;

namespace OtakKvm.App.Tests;

/// <summary>
/// The tray relaunches once the .NET runtime it started on was uninstalled
/// and replaced (#67), at most once, and an unexpected exception with that
/// runtime gone is not answered with a message box.
/// </summary>
public sealed class RuntimeRemovalRelaunchTests
{
    private SharedFrameworkCheck _check = new(SharedFrameworkState.Installed, null);
    private int _relaunches;

    private RuntimeRemovalRelaunch Create() => new(() => _check, () => _relaunches++);

    [Theory]
    [InlineData(SharedFrameworkState.Installed)]
    [InlineData(SharedFrameworkState.RemovalInProgress)]
    [InlineData(SharedFrameworkState.RemovedWithoutReplacement)]
    public void OnPoll_DoesNotRelaunch_UnlessTheRuntimeWasReplaced(SharedFrameworkState state)
    {
        var relaunch = Create();
        _check = new(state, state == SharedFrameworkState.Installed ? null : "Microsoft.NETCore.App 10.0.13");

        relaunch.OnPoll();

        _relaunches.ShouldBe(0);
    }

    [Fact]
    public void OnPoll_RelaunchesOnce_AfterTheInstallerFinished()
    {
        var relaunch = Create();
        _check = new(SharedFrameworkState.RemovalInProgress, "Microsoft.NETCore.App 10.0.13");
        relaunch.OnPoll();
        _relaunches.ShouldBe(0);

        _check = new(SharedFrameworkState.Replaced, "Microsoft.NETCore.App 10.0.13");
        relaunch.OnPoll();
        relaunch.OnPoll();
        relaunch.OnUnexpectedException().ShouldBeTrue();

        _relaunches.ShouldBe(1, "a replacement that failed to start is not retried every poll");
    }

    [Fact]
    public void OnUnexpectedException_IsNotTheRuntimes_WhileItIsInstalled()
    {
        var relaunch = Create();

        relaunch.OnUnexpectedException().ShouldBeFalse();

        _relaunches.ShouldBe(0);
    }

    [Theory]
    [InlineData(SharedFrameworkState.RemovalInProgress)]
    [InlineData(SharedFrameworkState.RemovedWithoutReplacement)]
    public void OnUnexpectedException_IsTheRuntimes_WhenItIsGone(SharedFrameworkState state)
    {
        var relaunch = Create();
        _check = new(state, "Microsoft.WindowsDesktop.App 10.0.13");

        relaunch.OnUnexpectedException().ShouldBeTrue();

        _relaunches.ShouldBe(0, "nothing to start on yet");
    }

    [Fact]
    public void OnUnexpectedException_Relaunches_WhenTheRuntimeWasReplaced()
    {
        // The window was opened before the next poll noticed the removal.
        var relaunch = Create();
        _check = new(SharedFrameworkState.Replaced, "Microsoft.WindowsDesktop.App 10.0.13");

        relaunch.OnUnexpectedException().ShouldBeTrue();
        _relaunches.ShouldBe(1, "the next poll can be 5 s away");

        relaunch.OnUnexpectedException().ShouldBeTrue();
        relaunch.OnPoll();

        _relaunches.ShouldBe(1);
    }
}
