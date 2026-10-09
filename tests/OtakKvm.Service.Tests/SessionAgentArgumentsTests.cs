using OtakKvm.Service.SessionAgent;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The launcher-to-agent command line and the launcher's restart backoff.
/// </summary>
public sealed class SessionAgentArgumentsTests
{
    [Fact]
    public void CommandLine_RoundTripsAndLeavesOtherArgumentsForTheHost()
    {
        var original = new AgentCommandLine(@"Global\otak-kvm-agent-stop-42-1", 42);
        string[] args = ["--environment=Production", .. original.ToArguments()];

        var parsed = AgentCommandLine.Extract(args, out var rest);

        parsed.ShouldBe(original);
        rest.ShouldBe(["--environment=Production"]);
    }

    [Fact]
    public void CommandLine_IsNullWithoutAgentArguments()
    {
        AgentCommandLine.Extract(["--urls=x"], out var rest).ShouldBeNull();
        rest.ShouldBe(["--urls=x"]);
    }

    [Theory]
    [InlineData(AgentCommandLine.StopEventPrefix + "e")]
    [InlineData(AgentCommandLine.ParentPrefix + "12")]
    [InlineData(AgentCommandLine.StopEventPrefix + "e", AgentCommandLine.ParentPrefix + "0")]
    [InlineData(AgentCommandLine.StopEventPrefix + "e", AgentCommandLine.ParentPrefix + "-3")]
    [InlineData(AgentCommandLine.StopEventPrefix + "e", AgentCommandLine.ParentPrefix + "abc")]
    [InlineData(AgentCommandLine.StopEventPrefix, AgentCommandLine.ParentPrefix + "12")]
    public void CommandLine_RejectsIncompleteOrMalformedAgentArguments(params string[] args)
    {
        Should.Throw<ArgumentException>(() => AgentCommandLine.Extract(args, out _));
    }

    [Fact]
    public void RestartPolicy_DoublesUpToTheCapWithBoundedJitter()
    {
        var policy = new AgentRestartPolicy(new Random(1));

        var delays = Enumerable.Range(0, 8).Select(_ => policy.NextDelay(TimeSpan.Zero).TotalSeconds).ToArray();

        double[] nominal = [1, 2, 4, 8, 16, 30, 30, 30];
        for (var i = 0; i < nominal.Length; i++)
        {
            delays[i].ShouldBeInRange(nominal[i] * 0.8, nominal[i] * 1.2);
        }

        policy.Failures.ShouldBe(8);
    }

    [Fact]
    public void RestartPolicy_StartsOverAfterAHealthyRunOrAReset()
    {
        var policy = new AgentRestartPolicy(new Random(1));
        for (var i = 0; i < 5; i++)
        {
            policy.NextDelay(TimeSpan.Zero);
        }

        policy.NextDelay(TimeSpan.FromMinutes(2)).TotalSeconds.ShouldBeInRange(0.8, 1.2);
        policy.Failures.ShouldBe(1);

        policy.Reset();
        policy.Failures.ShouldBe(0);
    }

    [Fact]
    public void RestartPolicy_NeverOverflowsAfterManyFailures()
    {
        var policy = new AgentRestartPolicy(new Random(1));
        for (var i = 0; i < 10_000; i++)
        {
            policy.NextDelay(TimeSpan.Zero).TotalSeconds.ShouldBeLessThanOrEqualTo(36);
        }
    }
}
