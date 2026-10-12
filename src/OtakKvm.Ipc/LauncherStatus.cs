using System.Text.Json;

namespace OtakKvm.Ipc;

/// <summary>What the installed Service's session-agent launcher is doing (#15).</summary>
public enum LauncherPhase
{
    /// <summary>The launcher started, or is starting an agent.</summary>
    Starting,

    /// <summary>No session owns the physical console (a session switch in progress).</summary>
    WaitingForSession,

    /// <summary>An agent runs in <see cref="LauncherStatus.Session"/>.</summary>
    Running,

    /// <summary>The agent ended or could not be started; the next one starts at <see cref="LauncherStatus.NextRestartAt"/>.</summary>
    RestartPending,

    /// <summary>The Service is stopping or stopped.</summary>
    Stopped,
}

/// <summary>Why the launcher's previous agent ended.</summary>
public enum AgentEndReason
{
    /// <summary>The agent exited on its own.</summary>
    Exited,

    /// <summary>The agent missed the liveness checks and was stopped.</summary>
    Unresponsive,

    /// <summary>The agent could not be started.</summary>
    LaunchFailed,

    /// <summary>The console moved to another session; the agent moved with it.</summary>
    SessionChanged,
}

/// <summary>
/// The launcher's state, written by the Service to
/// <see cref="LauncherStatusFile.DefaultPath"/> on every change so the App
/// can tell "agent restarting" and "no console session" apart from "service
/// stopped" while the agent's pipe does not answer (#15). Enums travel as
/// text, like the connection status (#14).
/// </summary>
/// <param name="Phase">A <see cref="LauncherPhase"/> name.</param>
/// <param name="UpdatedAt">When the launcher wrote this.</param>
/// <param name="Session">The console session the agent runs (or will run) in.</param>
/// <param name="AgentProcessId">The running agent; null when none runs.</param>
/// <param name="AgentStartedAt">When the running agent was started.</param>
/// <param name="LastEnd">An <see cref="AgentEndReason"/> name for the previous agent; null before the first one ended.</param>
/// <param name="LastExitCode">The previous agent's exit code; null when it never started.</param>
/// <param name="NextRestartAt">When the next agent starts, while <see cref="LauncherPhase.RestartPending"/>.</param>
/// <param name="Failures">Consecutive failures counted by the restart policy.</param>
public sealed record LauncherStatus(
    string Phase,
    DateTimeOffset UpdatedAt,
    uint? Session = null,
    int? AgentProcessId = null,
    DateTimeOffset? AgentStartedAt = null,
    string? LastEnd = null,
    int? LastExitCode = null,
    DateTimeOffset? NextRestartAt = null,
    int Failures = 0);

/// <summary>
/// The file the launcher's status is shared through. It lives in the log
/// folder, which only SYSTEM and Administrators can write and Users can read
/// (see the Service's ProgramDataAcl); it holds no secrets.
/// </summary>
public static class LauncherStatusFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary><c>%ProgramData%\otak-kvm\logs\launcher-status.json</c>.</summary>
    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "otak-kvm",
        "logs",
        "launcher-status.json");

    /// <summary>
    /// Replaces the file in one step (a temporary file moved over it), so a
    /// reader sees the old or the new status, never half of one. Throws on
    /// I/O and access errors.
    /// </summary>
    public static void Write(string path, LauncherStatus status)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(status);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(status, Json));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The status in <paramref name="path"/>; null when it is missing, unreadable or not a status.</summary>
    /// <remarks>The file is opened with delete sharing, so a read never makes the Service's next <see cref="Write"/> fail.</remarks>
    public static LauncherStatus? TryRead(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<LauncherStatus>(stream, Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }
}
