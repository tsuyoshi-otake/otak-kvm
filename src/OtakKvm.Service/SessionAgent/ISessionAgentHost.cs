namespace OtakKvm.Service.SessionAgent;

/// <summary>
/// The operating-system side of the session agent: which session owns the
/// physical console, and starting the agent inside it. Split out so the
/// launcher's supervision logic is testable without LocalSystem.
/// </summary>
public interface ISessionAgentHost
{
    /// <summary>The session attached to the physical console, or null while none is (a session switch in progress).</summary>
    uint? ActiveConsoleSessionId();

    /// <summary>Starts the agent in <paramref name="sessionId"/>. Throws when it cannot be started.</summary>
    IAgentProcess Launch(uint sessionId);
}

/// <summary>One running session agent, owned by the launcher until disposed.</summary>
public interface IAgentProcess : IDisposable
{
    int ProcessId { get; }

    /// <summary>Completes with the exit code once the process has exited.</summary>
    Task<int> Exited { get; }

    /// <summary>Asks the agent to shut down gracefully (it stops its host and exits).</summary>
    void RequestStop();

    /// <summary>Terminates the process; used only after a graceful stop timed out.</summary>
    void Kill();
}
