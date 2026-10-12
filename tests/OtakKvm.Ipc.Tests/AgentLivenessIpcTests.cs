using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.Ipc.Tests;

/// <summary>
/// The contracts that let the Service and the App see a restarting or hung
/// agent (#15): the agent's liveness answer over the pipe, and the launcher
/// status the Service shares through a file.
/// </summary>
public sealed class AgentLivenessIpcTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 10, 12, 9, 30, 0, TimeSpan.Zero);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"otak-kvm-launcher-{Guid.NewGuid():N}");

    public AgentLivenessIpcTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task GetAgentHealth_CarriesTheProcessAndTheHookThread(bool? hooksResponsive)
    {
        var pipeName = $"otak-kvm-test-{Guid.NewGuid():N}";
        await using var server = new NdjsonRpcServer(pipeName);
        server.RegisterMethod<AgentHealthSnapshot>(OtakKvmIpcConstants.GetAgentHealthMethod, (_, _) =>
            Task.FromResult(new AgentHealthSnapshot(4242, hooksResponsive)));
        server.Start();

        await using var client = await OtakKvmServiceClient.ConnectAsync(
            connectTimeout: TimeSpan.FromSeconds(5), pipeName: pipeName);
        var health = await client.GetAgentHealthAsync(TestContext.Current.CancellationToken);

        health.ShouldBe(new AgentHealthSnapshot(4242, hooksResponsive));
    }

    [Fact]
    public void LauncherStatusFile_RoundTripsEveryField()
    {
        var path = Path.Combine(_directory, "launcher-status.json");
        var status = new LauncherStatus(
            nameof(LauncherPhase.RestartPending),
            At,
            Session: 2,
            AgentProcessId: null,
            AgentStartedAt: At.AddMinutes(-5),
            LastEnd: nameof(AgentEndReason.Unresponsive),
            LastExitCode: 1,
            NextRestartAt: At.AddSeconds(4),
            Failures: 2);

        LauncherStatusFile.Write(path, status);

        LauncherStatusFile.TryRead(path).ShouldBe(status);
        File.Exists(path + ".tmp").ShouldBeFalse();
    }

    [Fact]
    public void LauncherStatusFile_ReplacesThePreviousStatus()
    {
        var path = Path.Combine(_directory, "launcher-status.json");
        LauncherStatusFile.Write(path, new LauncherStatus(nameof(LauncherPhase.Running), At, Session: 1, AgentProcessId: 10));
        var next = new LauncherStatus(nameof(LauncherPhase.WaitingForSession), At.AddSeconds(1));

        LauncherStatusFile.Write(path, next);

        LauncherStatusFile.TryRead(path).ShouldBe(next);
    }

    [Fact]
    public void LauncherStatusFile_StoresEnumsAsText()
    {
        // The App reads names, so an App older than the Service still reads
        // the file when a new phase appears (it shows "cannot connect").
        var path = Path.Combine(_directory, "launcher-status.json");
        LauncherStatusFile.Write(path, new LauncherStatus(nameof(LauncherPhase.Running), At, LastEnd: nameof(AgentEndReason.Exited)));

        var json = File.ReadAllText(path);

        json.ShouldContain("\"phase\":\"Running\"");
        json.ShouldContain("\"lastEnd\":\"Exited\"");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("[1, 2]")]
    [InlineData("null")]
    public void LauncherStatusFile_TryRead_IsNullForAMissingOrBrokenFile(string? content)
    {
        var path = Path.Combine(_directory, "launcher-status.json");
        if (content is not null)
        {
            File.WriteAllText(path, content);
        }

        LauncherStatusFile.TryRead(path).ShouldBeNull();
    }

    [Fact]
    public void LauncherStatusFile_DefaultPath_IsInTheLogFolder()
    {
        LauncherStatusFile.DefaultPath.ShouldBe(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "otak-kvm", "logs", "launcher-status.json"));
    }
}
