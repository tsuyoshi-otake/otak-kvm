using System.Diagnostics;

namespace OtakKvm.Service;

/// <summary>
/// The process that runs the KVM (the session agent, or the console host),
/// as <c>getState</c> and the health line report it (#14): a restarted agent
/// shows as a new id and start time, which the worker's uptime alone hides.
/// </summary>
/// <param name="Id">Process id.</param>
/// <param name="StartedAt">When the process started (UTC).</param>
public sealed record AgentProcess(int Id, DateTimeOffset StartedAt)
{
    /// <summary>Read the current process.</summary>
    public static AgentProcess Current()
    {
        using var self = Process.GetCurrentProcess();
        return new AgentProcess(self.Id, new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero));
    }
}
