namespace OtakKvm.Ipc;

/// <summary>
/// The session agent's answer to the launcher's liveness check
/// (<see cref="OtakKvmIpcConstants.GetAgentHealthMethod"/>, #15).
/// </summary>
/// <param name="ProcessId">The agent that answered; the launcher checks it is the one it started.</param>
/// <param name="HooksResponsive">
/// Whether the input hook thread ran a no-op within the deadline; null when
/// input capture is not running.
/// </param>
public sealed record AgentHealthSnapshot(int ProcessId, bool? HooksResponsive);
