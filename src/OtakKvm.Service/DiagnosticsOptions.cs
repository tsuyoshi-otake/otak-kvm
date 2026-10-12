using Serilog.Events;

namespace OtakKvm.Service;

/// <summary>
/// Settings of the machine-analysable diagnostics log (<c>diag-*.jsonl</c>)
/// and the periodic health snapshot. Bound from <c>OtakKvm:Diagnostics</c>;
/// environment variables use <c>OTAKKVM__DIAGNOSTICS__*</c>. See
/// <c>docs/LOGGING.md</c>.
/// </summary>
public sealed class DiagnosticsOptions
{
    /// <summary>Configuration path of this section.</summary>
    public const string SectionPath = OtakKvmOptions.SectionName + ":Diagnostics";

    /// <summary>
    /// Write the JSON diagnostics file. Off leaves the console and
    /// <c>service-*.log</c> exactly as they were; the health snapshot is then
    /// still logged at Information when <see cref="HealthIntervalSeconds"/> is
    /// positive.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Lowest level written to the diagnostics file: Verbose, Debug,
    /// Information, Warning or Error (case-insensitive). Anything else falls
    /// back to Debug. Raising it to Verbose adds the guarded per-event
    /// Trace lines, which is a lot of output.
    /// </summary>
    public string MinimumLevel { get; set; } = "Debug";

    /// <summary>
    /// Seconds between health snapshots (EventId 9001); 0 or less turns the
    /// snapshot off.
    /// </summary>
    public int HealthIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Days of diagnostics files kept; a daily file is deleted once its day is
    /// more than this many days old (#16). 0 or less counts as 1.
    /// </summary>
    public int RetainedDays { get; set; } = 14;

    /// <summary>
    /// Upper bound on the diagnostics files kept (daily files plus size-roll
    /// parts), so a day that logs heavily cannot fill the disk: at most this
    /// many times <see cref="MaxFileSizeMegabytes"/>. Whichever of this and
    /// <see cref="RetainedDays"/> is reached first deletes the oldest files.
    /// </summary>
    public int RetainedFileCount { get; set; } = 30;

    /// <summary>Size at which a diagnostics file rolls over to a new part.</summary>
    public int MaxFileSizeMegabytes { get; set; } = 20;

    /// <summary>The level the file sink runs at (<see cref="MinimumLevel"/> or Debug when unparsable).</summary>
    public LogEventLevel EffectiveMinimumLevel =>
        Enum.TryParse<LogEventLevel>(MinimumLevel, ignoreCase: true, out var level)
            && Enum.IsDefined(level)
            ? level
            : LogEventLevel.Debug;

    /// <summary>True when <see cref="MinimumLevel"/> is a known level name.</summary>
    public bool MinimumLevelIsValid =>
        Enum.TryParse<LogEventLevel>(MinimumLevel, ignoreCase: true, out var level) && Enum.IsDefined(level);

    /// <summary>Snapshot period, or null when snapshots are off.</summary>
    public TimeSpan? HealthInterval =>
        HealthIntervalSeconds > 0 ? TimeSpan.FromSeconds(HealthIntervalSeconds) : null;
}
