using OtakKvm.App.ViewModels;
using OtakKvm.Ipc;

namespace OtakKvm.App.Tests;

/// <summary>
/// What the tray shows while the agent's pipe does not answer (#15): a
/// stopped Service, a restarting agent and a missing console session read
/// differently, in words and in colour.
/// </summary>
public class ServiceOutageStatusTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 9, 0, 0, TimeSpan.Zero);

    private static LauncherStatus Launcher(
        LauncherPhase phase,
        DateTimeOffset? startedAt = null,
        AgentEndReason? lastEnd = null,
        DateTimeOffset? nextRestartAt = null,
        int failures = 0) =>
        new(phase.ToString(), Now.AddSeconds(-1), Session: 1, AgentProcessId: phase == LauncherPhase.Running ? 4242 : null,
            AgentStartedAt: startedAt, LastEnd: lastEnd?.ToString(), LastExitCode: lastEnd is null ? null : 1,
            NextRestartAt: nextRestartAt, Failures: failures);

    private static (TrayState State, string Tooltip) For(string service, LauncherStatus? launcher = null)
    {
        var outage = ServiceOutageStatus.For(Enum.Parse<ServiceRunState>(service), launcher, Now);
        return (outage.State, outage.Tooltip);
    }

    [Fact]
    public void AStoppedService_IsRed_AndSaysStopped()
    {
        // The launcher's last file must not matter once the SCM says stopped.
        For("Stopped", Launcher(LauncherPhase.Running, startedAt: Now.AddSeconds(-2)))
            .ShouldBe((TrayState.Error, ServiceOutageStatus.ServiceStoppedTooltip));
    }

    [Fact]
    public void AStoppingService_IsRed_AndSaysStopping()
    {
        For("StopPending").ShouldBe((TrayState.Error, ServiceOutageStatus.ServiceStoppingTooltip));
    }

    [Fact]
    public void AStartingService_IsAmber()
    {
        For("StartPending").ShouldBe((TrayState.Connecting, ServiceOutageStatus.ServiceStartingTooltip));
    }

    [Theory]
    [InlineData("NotInstalled")]
    [InlineData("Unknown")]
    [InlineData("Paused")]
    public void AnUnknownOrMissingService_IsRed_AndSaysItCannotConnect(string service)
    {
        For(service, Launcher(LauncherPhase.Running, startedAt: Now)).ShouldBe((TrayState.Error, TrayStatus.ServiceDownTooltip));
    }

    [Fact]
    public void ARunningServiceWithoutAStatusFile_IsRed_AndSaysItCannotConnect()
    {
        // An older Service, or the file could not be read.
        For("Running").ShouldBe((TrayState.Error, TrayStatus.ServiceDownTooltip));
    }

    [Fact]
    public void NoConsoleSession_IsGrey_AndSaysSo()
    {
        For("Running", Launcher(LauncherPhase.WaitingForSession))
            .ShouldBe((TrayState.Disconnected, ServiceOutageStatus.WaitingForSessionTooltip));
    }

    [Fact]
    public void AStartingLauncher_IsAmber()
    {
        For("Running", Launcher(LauncherPhase.Starting)).ShouldBe((TrayState.Connecting, ServiceOutageStatus.AgentStartingTooltip));
    }

    [Fact]
    public void AnAgentStartedJustNow_IsAmber_UntilItsPipeIsUp()
    {
        For("Running", Launcher(LauncherPhase.Running, startedAt: Now - ServiceOutageStatus.AgentStartupGrace + TimeSpan.FromSeconds(1)))
            .ShouldBe((TrayState.Connecting, ServiceOutageStatus.AgentStartingTooltip));
    }

    [Fact]
    public void AnAgentRunningPastTheGrace_WithoutAPipe_IsRed_AndSaysItDoesNotRespond()
    {
        For("Running", Launcher(LauncherPhase.Running, startedAt: Now - ServiceOutageStatus.AgentStartupGrace))
            .ShouldBe((TrayState.Error, ServiceOutageStatus.AgentNotRespondingTooltip));
        For("Running", Launcher(LauncherPhase.Running, startedAt: null))
            .ShouldBe((TrayState.Error, ServiceOutageStatus.AgentNotRespondingTooltip));
    }

    [Fact]
    public void ARestartingAgent_IsAmber_AndCountsDown()
    {
        For("Running", Launcher(LauncherPhase.RestartPending, lastEnd: AgentEndReason.Exited, nextRestartAt: Now.AddSeconds(4.2), failures: 2))
            .ShouldBe((TrayState.Connecting, "otak-kvm — エージェントを再起動しています（あと 5 秒）"));
    }

    [Fact]
    public void AnUnresponsiveAgentBeingRestarted_SaysSo()
    {
        For("Running", Launcher(LauncherPhase.RestartPending, lastEnd: AgentEndReason.Unresponsive, nextRestartAt: Now.AddSeconds(1), failures: 1))
            .ShouldBe((TrayState.Connecting, "otak-kvm — 応答しないエージェントを再起動しています（あと 1 秒）"));
    }

    [Fact]
    public void ARestartDueNow_DropsTheCountdown()
    {
        For("Running", Launcher(LauncherPhase.RestartPending, lastEnd: AgentEndReason.Exited, nextRestartAt: Now.AddSeconds(-3), failures: 1))
            .ShouldBe((TrayState.Connecting, "otak-kvm — エージェントを再起動しています"));
        For("Running", Launcher(LauncherPhase.RestartPending, lastEnd: AgentEndReason.LaunchFailed, nextRestartAt: null, failures: 1))
            .ShouldBe((TrayState.Connecting, "otak-kvm — エージェントを再起動しています"));
    }

    [Fact]
    public void AnAgentFailingRepeatedly_IsRed_AndSaysHowOften()
    {
        For("Running", Launcher(LauncherPhase.RestartPending, lastEnd: AgentEndReason.Exited, nextRestartAt: Now.AddSeconds(16), failures: ServiceOutageStatus.RepeatedFailures))
            .ShouldBe((TrayState.Error, "otak-kvm — エージェントが繰り返し停止しています（3 回目、あと 16 秒で再起動）"));
        For("Running", Launcher(LauncherPhase.RestartPending, lastEnd: AgentEndReason.Unresponsive, nextRestartAt: Now, failures: 7))
            .ShouldBe((TrayState.Error, "otak-kvm — エージェントが繰り返し停止しています（7 回目）"));
    }

    [Fact]
    public void ARestartLongOverdue_IsRed()
    {
        // The launcher wrote "restart in 1 s" and then nothing: it is stuck.
        For("Running", Launcher(LauncherPhase.RestartPending, lastEnd: AgentEndReason.Exited,
                nextRestartAt: Now - ServiceOutageStatus.AgentStartupGrace - TimeSpan.FromSeconds(1), failures: 1))
            .ShouldBe((TrayState.Error, ServiceOutageStatus.RestartOverdueTooltip));
        For("Running", Launcher(LauncherPhase.RestartPending, lastEnd: AgentEndReason.Exited,
                nextRestartAt: Now - ServiceOutageStatus.AgentStartupGrace, failures: 1))
            .State.ShouldBe(TrayState.Connecting);
    }

    [Fact]
    public void AStoppedLauncher_IsRed_AndSaysTheServiceIsStopping()
    {
        For("Running", Launcher(LauncherPhase.Stopped)).ShouldBe((TrayState.Error, ServiceOutageStatus.ServiceStoppingTooltip));
    }

    [Theory]
    [InlineData("Hibernating")]
    [InlineData("")]
    [InlineData(null)]
    public void APhaseThisAppDoesNotKnow_IsRed_AndSaysItCannotConnect(string? phase)
    {
        var status = new LauncherStatus(phase!, Now);

        For("Running", status).ShouldBe((TrayState.Error, TrayStatus.ServiceDownTooltip));
    }

    [Fact]
    public void EveryTooltip_FitsTheShellLimit()
    {
        For("Running", Launcher(LauncherPhase.RestartPending, lastEnd: AgentEndReason.Unresponsive, nextRestartAt: Now.AddMinutes(30), failures: int.MaxValue))
            .Tooltip.Length.ShouldBeLessThanOrEqualTo(TrayStatus.MaxTooltipLength);
    }

    [Theory]
    [InlineData(1u, "Stopped")]
    [InlineData(2u, "StartPending")]
    [InlineData(3u, "StopPending")]
    [InlineData(4u, "Running")]
    [InlineData(5u, "Paused")]
    [InlineData(6u, "Paused")]
    [InlineData(7u, "Paused")]
    [InlineData(0u, "Unknown")]
    [InlineData(8u, "Unknown")]
    public void ScmStates_MapToRunStates(uint scmState, string expected)
    {
        ServiceControlQuery.FromScmState(scmState).ShouldBe(Enum.Parse<ServiceRunState>(expected));
    }

    [Fact]
    public void Query_ForAServiceThatDoesNotExist_IsNotInstalled()
    {
        ServiceControlQuery.Query($"otak-kvm-test-{Guid.NewGuid():N}").ShouldBe(ServiceRunState.NotInstalled);
    }
}
