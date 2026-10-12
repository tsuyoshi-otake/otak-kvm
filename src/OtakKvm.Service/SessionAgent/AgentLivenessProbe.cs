using OtakKvm.Ipc;

namespace OtakKvm.Service.SessionAgent;

/// <summary>
/// The launcher's liveness check over the agent's control pipe (#15). The
/// pipe's DACL lets LocalSystem in, so the Service in session 0 reaches the
/// agent it started in the console session.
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
