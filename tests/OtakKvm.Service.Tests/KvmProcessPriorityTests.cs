using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The KVM process's priority class (#64): raised to AboveNormal at start so
/// a program that keeps every CPU busy at Normal does not starve the hooks
/// and the transports, never lowered, logged as 9010. The effect is checked
/// on a child process, so the test process keeps its own class.
/// </summary>
public sealed class KvmProcessPriorityTests
{
    [Theory]
    [InlineData(ProcessPriorityClass.Idle)]
    [InlineData(ProcessPriorityClass.BelowNormal)]
    [InlineData(ProcessPriorityClass.Normal)]
    public void Target_RaisesALowerClass_ToAboveNormal(ProcessPriorityClass current) =>
        KvmProcessPriority.Target(current).ShouldBe(ProcessPriorityClass.AboveNormal);

    [Theory]
    [InlineData(ProcessPriorityClass.AboveNormal)]
    [InlineData(ProcessPriorityClass.High)]
    [InlineData(ProcessPriorityClass.RealTime)]
    [InlineData((ProcessPriorityClass)0x12345)]
    public void Target_KeepsAboveNormalOrHigher_AndAClassItDoesNotKnow(ProcessPriorityClass current) =>
        KvmProcessPriority.Target(current).ShouldBeNull();

    [Fact]
    public void Raise_SetsAboveNormal_OnANormalProcess_AndLogsIt()
    {
        using var child = StartIdleChild();
        try
        {
            child.PriorityClass = ProcessPriorityClass.Normal;
            var log = new DiagnosticLogCapture<KvmProcessPriorityTests>();

            KvmProcessPriority.Raise(child, log).ShouldBe(ProcessPriorityOutcome.Raised);

            child.Refresh();
            child.PriorityClass.ShouldBe(ProcessPriorityClass.AboveNormal);
            var entry = log.Entries.ShouldHaveSingleItem();
            entry.EventId.Id.ShouldBe(9010);
            entry.Level.ShouldBe(LogLevel.Information);
            entry.Prop<ProcessPriorityClass>("PriorityClass").ShouldBe(ProcessPriorityClass.AboveNormal);
            entry.Prop<ProcessPriorityClass>("Before").ShouldBe(ProcessPriorityClass.Normal);
            entry.Prop<ProcessPriorityOutcome>("Outcome").ShouldBe(ProcessPriorityOutcome.Raised);
        }
        finally
        {
            Stop(child);
        }
    }

    [Fact]
    public void Raise_KeepsAClassSetHigherByHand()
    {
        using var child = StartIdleChild();
        try
        {
            child.PriorityClass = ProcessPriorityClass.High;
            var log = new DiagnosticLogCapture<KvmProcessPriorityTests>();

            KvmProcessPriority.Raise(child, log).ShouldBe(ProcessPriorityOutcome.Kept);

            child.Refresh();
            child.PriorityClass.ShouldBe(ProcessPriorityClass.High);
            var entry = log.Entries.ShouldHaveSingleItem();
            entry.EventId.Id.ShouldBe(9010);
            entry.Level.ShouldBe(LogLevel.Information);
            entry.Prop<ProcessPriorityClass>("PriorityClass").ShouldBe(ProcessPriorityClass.High);
            entry.Prop<ProcessPriorityOutcome>("Outcome").ShouldBe(ProcessPriorityOutcome.Kept);
        }
        finally
        {
            Stop(child);
        }
    }

    [Fact]
    public void Raise_DoesNotThrow_ForAProcessItCannotRaise_AndLogsAWarning()
    {
        using var child = StartIdleChild();
        Stop(child);
        var log = new DiagnosticLogCapture<KvmProcessPriorityTests>();

        KvmProcessPriority.Raise(child, log).ShouldBe(ProcessPriorityOutcome.Failed);

        var entry = log.Entries.ShouldHaveSingleItem();
        entry.EventId.Id.ShouldBe(9010);
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<ProcessPriorityOutcome>("Outcome").ShouldBe(ProcessPriorityOutcome.Failed);
        entry.Exception.ShouldNotBeNull();
    }

    // A windowless process that only waits (about a minute at most).
    private static Process StartIdleChild() =>
        Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 60 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

    private static void Stop(Process child)
    {
        if (!child.HasExited)
        {
            child.Kill();
        }

        child.WaitForExit(5000).ShouldBeTrue();
    }
}
