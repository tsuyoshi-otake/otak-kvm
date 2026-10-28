namespace OtakKvm.Core.Runtime;

/// <summary>What <see cref="SharedFrameworkWatch.Check"/> found.</summary>
public enum SharedFrameworkState
{
    /// <summary>Every watched framework is still installed, or nothing is watched.</summary>
    Installed,

    /// <summary>
    /// A watched framework is gone while Windows Installer still runs: the
    /// uninstall can still roll back. Check again later.
    /// </summary>
    RemovalInProgress,

    /// <summary>
    /// A watched framework is gone, no installation runs, and another release
    /// of the same major version is installed for each one that is gone: a new
    /// process of this app starts on it.
    /// </summary>
    Replaced,

    /// <summary>
    /// A watched framework is gone with no release of its major version left:
    /// a new process of this app would not start.
    /// </summary>
    RemovedWithoutReplacement,
}

/// <summary>
/// The outcome of one <see cref="SharedFrameworkWatch.Check"/>: the state and,
/// unless it is <see cref="SharedFrameworkState.Installed"/>, the framework
/// that is gone as "Name Version" (the one without a replacement, if any).
/// </summary>
public readonly record struct SharedFrameworkCheck(SharedFrameworkState State, string? Removed);

/// <summary>
/// Notices that a .NET shared framework this process runs on was uninstalled
/// while it runs (#67). otak-kvm is published framework-dependent, so
/// Microsoft Update services its runtime, and installing a new patch removes
/// the previous one. A process that started on the removed one keeps only
/// the assemblies it had already loaded: the first load of any other one
/// (the tray's window needs UIAutomationProvider the first time it is shown)
/// fails with <see cref="FileNotFoundException"/>, and the process cannot
/// recover. It has to be started again.
/// <para>
/// A framework is watched through its deps.json
/// (<c>shared\&lt;Name&gt;\&lt;Version&gt;\&lt;Name&gt;.deps.json</c>), which
/// the host reads at start and closes: nothing keeps it open, so the
/// uninstall deletes it even while the framework's dlls are in use. Only
/// files that existed when the watch was made are watched, so a layout
/// without them (a self-contained publish) is never reported as removed.
/// </para>
/// <para>
/// A replacement is another release (not a prerelease) of the same major
/// version with its deps.json in place: what the default roll-forward policy
/// (Minor) starts an app on that asks for <c>Major.0.0</c>.
/// </para>
/// </summary>
public sealed class SharedFrameworkWatch
{
    /// <summary>The host property listing the deps.json of the app and of each framework it runs on.</summary>
    internal const string DepsFilesProperty = "APP_CONTEXT_DEPS_FILES";

    private readonly IReadOnlyList<SharedFramework> _watched;
    private readonly Func<bool> _isInstallerRunning;

    /// <param name="depsFiles">
    /// Candidate deps.json paths; those not laid out as a shared framework
    /// (<c>&lt;Name&gt;\&lt;Version&gt;\&lt;Name&gt;.deps.json</c>) or not
    /// present now are left out.
    /// </param>
    /// <param name="isInstallerRunning">Whether Windows Installer executes an installation (<see cref="WindowsInstallerActivity.IsRunning"/>).</param>
    public SharedFrameworkWatch(IEnumerable<string> depsFiles, Func<bool> isInstallerRunning)
    {
        ArgumentNullException.ThrowIfNull(depsFiles);
        _isInstallerRunning = isInstallerRunning ?? throw new ArgumentNullException(nameof(isInstallerRunning));
        _watched = [.. depsFiles
            .Select(SharedFramework.TryParse)
            .OfType<SharedFramework>()
            .Where(f => File.Exists(f.DepsFile))
            .DistinctBy(f => f.DepsFile, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The watch for the frameworks this process runs on, as the host reported them.</summary>
    public static SharedFrameworkWatch ForThisProcess(Func<bool> isInstallerRunning) =>
        new(DepsFilesOfThisProcess(), isInstallerRunning);

    /// <summary>The frameworks watched, as "Name Version".</summary>
    public IReadOnlyList<string> Watched => [.. _watched.Select(f => f.ToString())];

    /// <summary>
    /// Looks at the disk now. Only when a watched framework is gone does it ask
    /// whether an installer runs and list the framework folders.
    /// </summary>
    public SharedFrameworkCheck Check()
    {
        SharedFramework? firstGone = null;
        SharedFramework? unreplaced = null;
        foreach (var framework in _watched)
        {
            if (File.Exists(framework.DepsFile))
            {
                continue;
            }

            firstGone ??= framework;
            if (unreplaced is null && !HasReplacement(framework))
            {
                unreplaced = framework;
            }
        }

        if (firstGone is null)
        {
            return new(SharedFrameworkState.Installed, null);
        }

        if (_isInstallerRunning())
        {
            return new(SharedFrameworkState.RemovalInProgress, firstGone.ToString());
        }

        return unreplaced is null
            ? new(SharedFrameworkState.Replaced, firstGone.ToString())
            : new(SharedFrameworkState.RemovedWithoutReplacement, unreplaced.ToString());
    }

    private static IEnumerable<string> DepsFilesOfThisProcess() =>
        (AppContext.GetData(DepsFilesProperty) as string ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool HasReplacement(SharedFramework removed)
    {
        IEnumerable<string> versions;
        try
        {
            versions = Directory.EnumerateDirectories(removed.FrameworkDirectory).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The whole framework folder is gone, or unreadable: a new process
            // may not start, so this one is not told to restart.
            return false;
        }

        return versions.Any(directory =>
        {
            var version = Path.GetFileName(directory);
            return !string.Equals(version, removed.Version, StringComparison.OrdinalIgnoreCase)
                && SharedFramework.TryParseVersion(version, out var major, out var prerelease)
                && !prerelease
                && major == removed.Major
                && File.Exists(Path.Combine(directory, removed.Name + ".deps.json"));
        });
    }

    private sealed record SharedFramework(string Name, string Version, int Major, string FrameworkDirectory, string DepsFile)
    {
        public static SharedFramework? TryParse(string depsFile)
        {
            if (string.IsNullOrWhiteSpace(depsFile) || !Path.IsPathFullyQualified(depsFile))
            {
                return null;
            }

            var versionDirectory = Path.GetDirectoryName(depsFile);
            var frameworkDirectory = Path.GetDirectoryName(versionDirectory);
            if (versionDirectory is null || frameworkDirectory is null)
            {
                return null;
            }

            var name = Path.GetFileName(frameworkDirectory);
            var version = Path.GetFileName(versionDirectory);
            if (!string.Equals(Path.GetFileName(depsFile), name + ".deps.json", StringComparison.OrdinalIgnoreCase)
                || !TryParseVersion(version, out var major, out _))
            {
                // The app's own deps.json, or anything not laid out like a
                // shared framework.
                return null;
            }

            return new(name, version, major, frameworkDirectory, depsFile);
        }

        /// <summary>A framework folder name: <c>Major.Minor.Patch</c>, optionally followed by <c>-prerelease</c> or <c>+build</c>.</summary>
        public static bool TryParseVersion(string text, out int major, out bool prerelease)
        {
            var end = text.IndexOfAny(['-', '+']);
            prerelease = end >= 0 && text[end] == '-';
            if (System.Version.TryParse(end >= 0 ? text[..end] : text, out var parsed) && parsed.Build >= 0)
            {
                major = parsed.Major;
                return true;
            }

            major = 0;
            return false;
        }

        public override string ToString() => $"{Name} {Version}";
    }
}
