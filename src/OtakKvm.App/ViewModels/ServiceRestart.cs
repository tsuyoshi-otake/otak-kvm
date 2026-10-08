namespace OtakKvm.App.ViewModels;

public enum RestartOutcome
{
    /// <summary>The Service went away and answered again.</summary>
    Restarted,

    /// <summary>The Service kept answering; it never stopped.</summary>
    DidNotStop,

    /// <summary>The Service stopped but did not answer again in time.</summary>
    DidNotComeBack,
}

public sealed record RestartResult(RestartOutcome Outcome, TimeSpan Elapsed);

/// <summary>
/// "Restart the Service and tell me when it is back", shared by every page
/// that offers a restart. The request makes the Service exit so the SCM
/// recovery policy starts it again; a console (dev) run just exits. Success
/// requires seeing the Service go down and then answer a ping again, so the
/// old process answering for a moment is never mistaken for a restart.
/// A probe waits up to <see cref="ServiceConnection.ConnectTimeout"/> for the
/// pipe, so a down phase shorter than that can go unseen and is reported as
/// <see cref="RestartOutcome.DidNotStop"/>; the installed SCM policy restarts
/// after 5 s. A failure to send the request itself propagates as the client exception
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
        await using (var client = await ServiceConnection.ConnectAsync(ct))
        {
            await client.RestartServiceAsync(ct);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        progress?.Report("サービスの停止を待っています…");
        var stopDeadline = stopWait ?? StopWait;
        while (await IsUpAsync(ct))
        {
            if (sw.Elapsed >= stopDeadline)
            {
                return new RestartResult(RestartOutcome.DidNotStop, sw.Elapsed);
            }

            await Task.Delay(ProbeInterval, ct);
        }

        progress?.Report("サービスの起動を待っています…");
        var upDeadline = stopDeadline + (comeBackWait ?? ComeBackWait);
        while (!await IsUpAsync(ct))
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

    private static async Task<bool> IsUpAsync(CancellationToken ct)
    {
        try
        {
            await using var probe = await ServiceConnection.ConnectAsync(ct);
            return await probe.PingAsync(ct) == "pong";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }
}
