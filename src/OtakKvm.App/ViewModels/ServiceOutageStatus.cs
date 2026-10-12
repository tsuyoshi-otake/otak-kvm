using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

/// <summary>Icon colour and tooltip while the agent's pipe does not answer.</summary>
internal sealed record TrayOutage(TrayState State, string Tooltip);

/// <summary>
/// What the tray shows when the pipe does not accept a connection (#15):
/// the SCM says whether the Service runs at all, and the launcher's status
/// file says whether the agent is restarting, starting or waiting for a
/// console session. Kept apart from <see cref="TrayStatus"/>, which presents
/// an answer from the agent.
/// </summary>
internal static class ServiceOutageStatus
{
    public const string ServiceStoppedTooltip = "otak-kvm — サービスが停止しています";
    public const string ServiceStoppingTooltip = "otak-kvm — サービスが停止中です";
    public const string ServiceStartingTooltip = "otak-kvm — サービスを起動しています";
    public const string AgentStartingTooltip = "otak-kvm — エージェントを起動しています";
    public const string WaitingForSessionTooltip = "otak-kvm — コンソールのセッションを待っています";
    public const string AgentNotRespondingTooltip = "otak-kvm — エージェントが応答しません";
    public const string RestartOverdueTooltip = "otak-kvm — エージェントの再起動が遅れています";

    /// <summary>
    /// A running agent's pipe may not be up yet this long after its start;
    /// a restart may be this late before the tray says so.
    /// </summary>
    internal static readonly TimeSpan AgentStartupGrace = TimeSpan.FromSeconds(30);

    /// <summary>From this many failures in a row, a restart is a problem (red), not a hiccup (amber).</summary>
    internal const int RepeatedFailures = 3;

    public static TrayOutage For(ServiceRunState service, LauncherStatus? launcher, DateTimeOffset now) => service switch
    {
        ServiceRunState.Stopped => Red(ServiceStoppedTooltip),
        ServiceRunState.StopPending => Red(ServiceStoppingTooltip),
        ServiceRunState.StartPending => new(TrayState.Connecting, ServiceStartingTooltip),
        ServiceRunState.Running when launcher is not null => ForLauncher(launcher, now),
        _ => Red(TrayStatus.ServiceDownTooltip),
    };

    private static TrayOutage ForLauncher(LauncherStatus launcher, DateTimeOffset now)
    {
        if (!Enum.TryParse<LauncherPhase>(launcher.Phase, out var phase))
        {
            return Red(TrayStatus.ServiceDownTooltip);
        }

        return phase switch
        {
            LauncherPhase.WaitingForSession => new(TrayState.Disconnected, WaitingForSessionTooltip),
            LauncherPhase.Starting => new(TrayState.Connecting, AgentStartingTooltip),
            LauncherPhase.Running when launcher.AgentStartedAt is { } started && now - started < AgentStartupGrace
                => new(TrayState.Connecting, AgentStartingTooltip),
            LauncherPhase.Running => Red(AgentNotRespondingTooltip),
            LauncherPhase.RestartPending => ForRestart(launcher, now),
            LauncherPhase.Stopped => Red(ServiceStoppingTooltip),
            _ => Red(TrayStatus.ServiceDownTooltip),
        };
    }

    private static TrayOutage ForRestart(LauncherStatus launcher, DateTimeOffset now)
    {
        var left = launcher.NextRestartAt is { } next ? next - now : TimeSpan.Zero;
        if (left < -AgentStartupGrace)
        {
            return Red(RestartOverdueTooltip);
        }

        var seconds = (int)Math.Ceiling(left.TotalSeconds);
        if (launcher.Failures >= RepeatedFailures)
        {
            return Red(seconds > 0
                ? $"otak-kvm — エージェントが繰り返し停止しています（{launcher.Failures} 回目、あと {seconds} 秒で再起動）"
                : $"otak-kvm — エージェントが繰り返し停止しています（{launcher.Failures} 回目）");
        }

        var what = launcher.LastEnd == nameof(AgentEndReason.Unresponsive)
            ? "応答しないエージェントを再起動しています"
            : "エージェントを再起動しています";
        return new(TrayState.Connecting, seconds > 0 ? $"otak-kvm — {what}（あと {seconds} 秒）" : $"otak-kvm — {what}");
    }

    private static TrayOutage Red(string tooltip) => new(TrayState.Error, tooltip);
}
