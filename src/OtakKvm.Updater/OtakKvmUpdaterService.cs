using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Velopack;

namespace OtakKvm.Updater;

/// <summary>
/// Thin wrapper over <see cref="UpdateManager"/> that the App and Service
/// share. The manager is created lazily so a build running without
/// Velopack metadata (e.g. a plain <c>dotnet run</c> during development)
/// returns cleanly from every method rather than throwing.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="AppBootstrap"/> is the single entry point the App's
/// <c>Main()</c> calls to register with Velopack's bootstrapper — this
/// handles first-run install, post-update migration, etc. Must be called
/// <i>before</i> any UI is shown.
/// </para>
/// <para>
/// Feed URL is <c>GITHUB_RELEASES_URL</c> — populated at release time by
/// the <c>.github/workflows/release.yml</c> workflow with
/// <c>https://github.com/{owner}/otak-kvm/releases/latest/download</c>.
/// When unset, the update check becomes a no-op.
/// </para>
/// </remarks>
public sealed class OtakKvmUpdaterService
{
    public const string FeedEnvVar = "OTAKKVM_UPDATE_FEED";

    private readonly ILogger _logger;
    private readonly UpdateManager? _manager;

    public OtakKvmUpdaterService(ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
        var feed = Environment.GetEnvironmentVariable(FeedEnvVar);
        if (string.IsNullOrWhiteSpace(feed))
        {
            _manager = null;
            return;
        }

        try
        {
            _manager = new UpdateManager(feed);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "UpdateManager construction failed; auto-update disabled");
            _manager = null;
        }
    }

    public bool IsAvailable => _manager is not null && _manager.IsInstalled;

    /// <summary>
    /// Register with Velopack's bootstrapper. Must be called early in
    /// <c>Main()</c>; returns false on plain dev runs so callers can skip.
    /// </summary>
    public static void AppBootstrap(ILogger? logger = null)
    {
        try
        {
            VelopackApp.Build().Run(logger ?? NullLogger.Instance);
        }
        catch (Exception ex)
        {
            // Plain dev runs throw "VelopackApp.Build().Run must be called"
            // when the binary isn't velopack-packed. That's fine.
            logger?.LogDebug(ex, "VelopackApp.Run threw on non-packaged run (expected in dev)");
        }
    }

    /// <summary>
    /// Non-blocking update check. On a match, downloads and applies the
    /// update then restarts the current process. Returns the discovered
    /// update info or <see langword="null"/> if none / not packaged.
    /// </summary>
    public async Task<UpdateInfo?> CheckAndApplyAsync(CancellationToken ct = default)
    {
        if (_manager is null)
        {
            return null;
        }

        try
        {
            var info = await _manager.CheckForUpdatesAsync().ConfigureAwait(false);
            if (info is null)
            {
                return null;
            }

            _logger.LogInformation(
                "Update available: {Version}", info.TargetFullRelease.Version);
            await _manager.DownloadUpdatesAsync(info).ConfigureAwait(false);
            _manager.ApplyUpdatesAndRestart(info);
            return info;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update check failed");
            return null;
        }
    }
}
