using Serilog;
using Serilog.Events;
using Serilog.Formatting.Json;

namespace OtakKvm.Service;

/// <summary>
/// Builds the service's Serilog pipeline: console and <c>service-*.log</c> at
/// Information as before, plus (when enabled) the <c>diag-*.jsonl</c> file at
/// the diagnostics level. Owns the one decision that makes the second sink
/// possible: the logger's global floor drops to the lower of the two levels
/// and each sink filters up to its own level.
/// </summary>
public static class DiagnosticsLogging
{
    /// <summary>Level of the console and <c>service-*.log</c> sinks.</summary>
    public const LogEventLevel MainLevel = LogEventLevel.Information;

    /// <summary>
    /// Daily <c>service-*.log</c> files kept, today's included: two weeks, like
    /// the diagnostics default (#16). Also used by the bootstrap logger.
    /// </summary>
    public const int MainLogRetainedFileCount = 14;

    /// <summary><c>%ProgramData%\otak-kvm\logs</c>, shared by every log file.</summary>
    public static string DefaultLogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "otak-kvm",
        "logs");

    public static LoggerConfiguration Configure(
        LoggerConfiguration configuration,
        string logDirectory,
        DiagnosticsOptions diagnostics)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrEmpty(logDirectory);
        ArgumentNullException.ThrowIfNull(diagnostics);

        var diagLevel = diagnostics.EffectiveMinimumLevel;
        var floor = diagnostics.Enabled && diagLevel < MainLevel ? diagLevel : MainLevel;

        configuration = configuration
            .MinimumLevel.Is(floor)
            // Framework categories stay at Information: the Debug floor is for our own code.
            .MinimumLevel.Override("Microsoft", LogEventLevel.Information)
            .MinimumLevel.Override("System", LogEventLevel.Information)
            .WriteTo.Console(restrictedToMinimumLevel: MainLevel)
            .WriteTo.File(
                Path.Combine(logDirectory, "service-.log"),
                restrictedToMinimumLevel: MainLevel,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: MainLogRetainedFileCount,
                shared: true);

        if (diagnostics.Enabled)
        {
            configuration = configuration.WriteTo.File(
                // renderMessage: true puts the human-readable line next to the
                // structured properties, so one file serves grep and scripts.
                new JsonFormatter(renderMessage: true),
                Path.Combine(logDirectory, "diag-.jsonl"),
                restrictedToMinimumLevel: diagLevel,
                fileSizeLimitBytes: Math.Max(1, diagnostics.MaxFileSizeMegabytes) * 1024L * 1024L,
                rollOnFileSizeLimit: true,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: Math.Max(1, diagnostics.RetainedFileCount),
                retainedFileTimeLimit: TimeSpan.FromDays(Math.Max(1, diagnostics.RetainedDays)),
                shared: true);
        }

        return configuration;
    }
}
