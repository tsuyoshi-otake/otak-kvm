using OtakKvm.Core.Runtime;

namespace OtakKvm.App;

/// <summary>
/// The tray's answer to the .NET runtime it runs on being uninstalled (#67):
/// once another release is installed and no installer runs any more, start
/// a new tray on it (the #50 replacement path) instead of carrying on with a
/// runtime that cannot load anything new. Relaunches at most once per
/// process, so a replacement that fails to start is not retried every poll.
/// </summary>
internal sealed class RuntimeRemovalRelaunch
{
    private readonly Func<SharedFrameworkCheck> _check;
    private readonly Action _relaunch;
    private bool _relaunchRequested;

    /// <param name="check">Reads the state of this process's runtime (<see cref="SharedFrameworkWatch.Check"/>).</param>
    /// <param name="relaunch">
    /// Queues the relaunch on the dispatcher. It must not run inline: the
    /// exception path calls this from inside the dispatcher's exception
    /// handler, and closing the window there can fail the same way again.
    /// </param>
    public RuntimeRemovalRelaunch(Func<SharedFrameworkCheck> check, Action relaunch)
    {
        _check = check ?? throw new ArgumentNullException(nameof(check));
        _relaunch = relaunch ?? throw new ArgumentNullException(nameof(relaunch));
    }

    /// <summary>On each tray poll: relaunch once the runtime was replaced.</summary>
    public void OnPoll() => RelaunchIfReplaced(_check());

    /// <summary>
    /// An unexpected exception reached the dispatcher. True when the runtime
    /// this process started on is gone: the exception is then most likely an
    /// assembly that can no longer load, and the caller must not show a
    /// message box, which needs UI Automation and fails the same way inside a
    /// window procedure (0xc000041d). Relaunches once the runtime was
    /// replaced; while an installer still runs, the next poll does.
    /// </summary>
    public bool OnUnexpectedException()
    {
        var check = _check();
        RelaunchIfReplaced(check);
        return check.State != SharedFrameworkState.Installed;
    }

    private void RelaunchIfReplaced(SharedFrameworkCheck check)
    {
        if (_relaunchRequested || check.State != SharedFrameworkState.Replaced)
        {
            return;
        }

        _relaunchRequested = true;
        _relaunch();
    }
}
