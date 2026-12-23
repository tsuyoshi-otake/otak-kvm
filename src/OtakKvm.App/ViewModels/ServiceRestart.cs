using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

public enum RestartOutcome
{
    /// <summary>The Service went away and answered again, or a new process answers.</summary>
    Restarted,

    /// <summary>The same Service process kept answering; it never stopped.</summary>
    DidNotStop,

    /// <summary>The Service stopped but did not answer again in time.</summary>
    DidNotComeBack,
}

public sealed record RestartResult(RestartOutcome Outcome, TimeSpan Elapsed);

/// <summary>
/// "Restart the Service and tell me when it is back", shared by every page
/// that offers a restart. The request makes the Service exit so the SCM
/// recovery policy starts it again; a console (dev) run just exits. Success
/// requires another process than before to answer
/// (<see cref="ServiceStatusSnapshot.AgentStartedAt"/> and
/// <see cref="ServiceStatusSnapshot.AgentProcessId"/>), or the Service to go
/// down and answer again, so the old process answering for a moment is never
/// mistaken for a restart. The process is what tells: a probe waits up to
/// <see cref="ServiceConnection.ConnectTimeout"/> for the pipe, and the
/// installed Service has a new agent up in about that time, so the down phase
/// usually goes unseen. A failure to send the request itself propagates as the client exception
/// (describe it with <see cref="FriendlyError"/>).
/// </summary>
public static class ServiceRestart
{
    public static readonly TimeSpan StopWait = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ComeBackWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromMilliseconds(500);

    public static async Task<RestartResult> RestartAndWaitAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        TimeSpan? stopWait = null,
        TimeSpan? comeBackWait = null)
    {
        progress?.Report("サービスに再起動を要求しています…");
        AgentIdentity before;
        await using (var client = await ServiceConnection.ConnectAsync(ct))
        {
            before = AgentIdentity.Of(await client.GetStateAsync(ct));
            await client.RestartServiceAsync(ct);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        progress?.Report("サービスの停止を待っています…");
        var stopDeadline = stopWait ?? StopWait;
        while (await ProbeAsync(ct) is { } now)
        {
            if (now.IsKnown && before.IsKnown && now != before)
            {
                return new RestartResult(RestartOutcome.Restarted, sw.Elapsed);
            }

            if (sw.Elapsed >= stopDeadline)
            {
                return new RestartResult(RestartOutcome.DidNotStop, sw.Elapsed);
            }

            await Task.Delay(ProbeInterval, ct);
        }

        progress?.Report("サービスの起動を待っています…");
        var upDeadline = stopDeadline + (comeBackWait ?? ComeBackWait);
        while (await ProbeAsync(ct) is null)
        {
            if (sw.Elapsed >= upDeadline)
            {
                return new RestartResult(RestartOutcome.DidNotComeBack, sw.Elapsed);
            }

            await Task.Delay(ProbeInterval, ct);
        }

        return new RestartResult(RestartOutcome.Restarted, sw.Elapsed);
    }

    /// <summary>User text for a finished restart.</summary>
    public static string Describe(RestartResult result) => result.Outcome switch
    {
        RestartOutcome.Restarted =>
            $"サービスを再起動しました（{result.Elapsed.TotalSeconds:F1} 秒）。",
        RestartOutcome.DidNotStop =>
            "サービスが停止しませんでした。サービスのログを確認してください。",
        _ =>
            "サービスが自動で起動しませんでした。コンソールで実行している場合は手動で起動し直してください。"
            + "Windows サービスとして登録している場合は「サービス」管理ツールで状態を確認してください。",
    };

    /// <summary>The process answering now; null when none does.</summary>
    private static async Task<AgentIdentity?> ProbeAsync(CancellationToken ct)
    {
        try
        {
            await using var probe = await ServiceConnection.ConnectAsync(ct);
            return AgentIdentity.Of(await probe.GetStateAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Which process answered; unknown from a Service that does not report it.</summary>
    private readonly record struct AgentIdentity(DateTimeOffset? StartedAt, int? ProcessId)
    {
        public bool IsKnown => StartedAt is not null && ProcessId is not null;

        public static AgentIdentity Of(ServiceStatusSnapshot state) => new(state.AgentStartedAt, state.AgentProcessId);
    }
}
