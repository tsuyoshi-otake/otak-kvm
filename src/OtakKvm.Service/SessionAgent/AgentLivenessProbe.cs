using OtakKvm.Ipc;

namespace OtakKvm.Service.SessionAgent;

/// <summary>
/// The launcher's liveness check over the agent's control pipe (#15). The
/// pipe's DACL lets LocalSystem in, and the agent accepts its launcher's
/// process id from session 0 although other clients must share its session
/// (PipeAccess.AllowSessionOrProcess), so the Service reaches the agent it
/// started in the console session.
/// </summary>
internal static class AgentLivenessProbe
{
    // The launcher bounds the whole probe (LivenessTimeout); this only keeps
    // a missing pipe from using all of it.
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    /// <summary>One <see cref="OtakKvmIpcConstants.GetAgentHealthMethod"/> round trip on a fresh connection.</summary>
    public static async Task<AgentHealthSnapshot?> QueryAsync(CancellationToken ct)
    {
        await using var client = await OtakKvmServiceClient.ConnectAsync(ConnectTimeout, ct).ConfigureAwait(false);
        return await client.GetAgentHealthAsync(ct).ConfigureAwait(false);
    }
}
