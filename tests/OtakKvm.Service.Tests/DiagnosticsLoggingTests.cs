using System.Text.Json;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using Serilog;
using Serilog.Extensions.Logging;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The real Serilog pipeline end to end: which level reaches which file, and
/// the JSON shape <c>tools/Analyze-KvmDiag.ps1</c> reads. Driven through
/// <see cref="SerilogLoggerFactory"/> (what <c>AddSerilog()</c> registers), so
/// Microsoft.Extensions.Logging's own level filters do not interfere.
/// </summary>
public sealed class DiagnosticsLoggingTests : IDisposable
{
    private static readonly MachineId PeerId = new(0x0000000Au);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "otak-kvm-tests-" + Guid.NewGuid().ToString("N"));

    public DiagnosticsLoggingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private void Run(DiagnosticsOptions options, Action<ILoggerFactory> write)
    {
        var serilog = DiagnosticsLogging.Configure(new LoggerConfiguration(), _dir, options).CreateLogger();
        try
        {
            using var factory = new SerilogLoggerFactory(serilog);
            write(factory);
        }
        finally
        {
            serilog.Dispose();
        }
    }

    private string[] DiagFiles() => [.. Directory.EnumerateFiles(_dir, "diag-*.jsonl")];

    private List<JsonElement> DiagEvents() =>
    [
        .. DiagFiles()
            .SelectMany(f => File.ReadAllLines(f))
            .Where(l => l.Length > 0)
            .Select(ParseLine),
    ];

    private string MainLog() =>
        string.Concat(Directory.EnumerateFiles(_dir, "service-*.log").Select(f => File.ReadAllText(f)));

    private string DiagPath(DateTime day) =>
        Path.Combine(_dir, "diag-" + day.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + ".jsonl");

    private string ServiceLogPath(DateTime day) =>
        Path.Combine(_dir, "service-" + day.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + ".log");

    private static JsonElement ParseLine(string line)
    {
        using var doc = JsonDocument.Parse(line);
        return doc.RootElement.Clone();
    }

    // The analyzer reads "Level" from every line, so a missing one must fail the test.
    private static string LevelOf(JsonElement e) => e.GetProperty("Level").GetString()!;

    private static int IdOf(JsonElement e) =>
        e.GetProperty("Properties").TryGetProperty("EventId", out var id) ? id.GetProperty("Id").GetInt32() : 0;

    private static JsonElement Props(JsonElement e) => e.GetProperty("Properties");

    [Fact]
    public void DebugLine_ReachesTheDiagFileButNeitherTheMainLogNorTheConsoleFloor()
    {
        Run(new DiagnosticsOptions(), factory =>
            factory.CreateLogger("OtakKvm.Test").LogDebug(KvmLogEvents.PeerAttached, "Marker-debug {PeerId}", PeerId));

        var evt = DiagEvents().ShouldHaveSingleItem();
        LevelOf(evt).ShouldBe("Debug");
        evt.GetProperty("RenderedMessage").GetString().ShouldBe("Marker-debug \"0x0000000A\"");
        IdOf(evt).ShouldBe(KvmLogEvents.PeerAttached.Id);
        Props(evt).GetProperty("EventId").GetProperty("Name").GetString().ShouldBe(nameof(KvmLogEvents.PeerAttached));
        Props(evt).GetProperty("PeerId").GetString().ShouldBe("0x0000000A");
        MainLog().ShouldNotContain("Marker-debug");
    }

    [Fact]
    public void InformationLine_GoesToBothFiles()
    {
        Run(new DiagnosticsOptions(), factory =>
            factory.CreateLogger("OtakKvm.Test").LogInformation(KvmLogEvents.PeerRegistered, "Marker-info {PeerId}", PeerId));

        DiagEvents().ShouldHaveSingleItem();
        MainLog().ShouldContain("Marker-info 0x0000000A");
    }

    [Fact]
    public void WarningWithException_CarriesTheExceptionTextInTheJson()
    {
        Run(new DiagnosticsOptions(), factory =>
            factory.CreateLogger("OtakKvm.Test").LogWarning(
                KvmLogEvents.SendFailed, new IOException("pipe broken"), "Marker-warn {PeerId}", PeerId));

        var evt = DiagEvents().ShouldHaveSingleItem();
        LevelOf(evt).ShouldBe("Warning");
        evt.GetProperty("Exception").GetString()!.ShouldContain("pipe broken");
        MainLog().ShouldContain("Marker-warn");
    }

    [Fact]
    public void FrameworkCategories_AreHeldAtInformationEvenWhenTheFloorIsDebug()
    {
        Run(new DiagnosticsOptions(), factory =>
        {
            var framework = factory.CreateLogger("Microsoft.Hosting.Lifetime");
            framework.LogDebug("Framework-debug");
            framework.LogInformation("Framework-info");
            var system = factory.CreateLogger("System.Net.Http.HttpClient");
            system.LogDebug("System-debug");
        });

        var messages = DiagEvents().Select(e => e.GetProperty("RenderedMessage").GetString()).ToArray();
        messages.ShouldBe(["Framework-info"]);
    }

    [Fact]
    public void Disabled_WritesNoDiagFileAndKeepsTheMainLogAtInformation()
    {
        Run(new DiagnosticsOptions { Enabled = false }, factory =>
        {
            var log = factory.CreateLogger("OtakKvm.Test");
            log.LogDebug("Marker-debug");
            log.LogInformation("Marker-info");
        });

        DiagFiles().ShouldBeEmpty();
        var main = MainLog();
        main.ShouldContain("Marker-info");
        main.ShouldNotContain("Marker-debug");
    }

    [Fact]
    public void RaisedMinimumLevel_IsHonouredByTheDiagFileOnly()
    {
        Run(new DiagnosticsOptions { MinimumLevel = "Warning" }, factory =>
        {
            var log = factory.CreateLogger("OtakKvm.Test");
            log.LogDebug("Marker-debug");
            log.LogInformation("Marker-info");
            log.LogWarning("Marker-warn");
        });

        DiagEvents().Select(e => e.GetProperty("RenderedMessage").GetString()).ShouldBe(["Marker-warn"]);
        var main = MainLog();
        main.ShouldContain("Marker-info");
        main.ShouldContain("Marker-warn");
        main.ShouldNotContain("Marker-debug");
    }

    [Fact]
    public void VerboseMinimumLevel_AddsTraceLinesToTheDiagFileOnly()
    {
        Run(new DiagnosticsOptions { MinimumLevel = "Verbose" }, factory =>
        {
            var log = factory.CreateLogger("OtakKvm.Test");
            log.LogTrace("Marker-trace");
            log.LogDebug("Marker-debug");
        });

        DiagEvents().Select(e => LevelOf(e)).ShouldBe(["Verbose", "Debug"]);
        MainLog().ShouldNotContain("Marker-trace");
    }

    [Fact]
    public void UnknownMinimumLevel_BehavesLikeDebug()
    {
        Run(new DiagnosticsOptions { MinimumLevel = "chatty" }, factory =>
            factory.CreateLogger("OtakKvm.Test").LogDebug("Marker-debug"));

        DiagEvents().ShouldHaveSingleItem();
    }

    [Fact]
    public void HealthLines_AreStructuredSoScriptsCanReadPeersMatrixAndSessions()
    {
        Run(new DiagnosticsOptions(), factory =>
        {
            var snapshot = new HealthSnapshot(
                new MachineId(0xA0000001u),
                new MachineId(0xA0000001u),
                TimeSpan.FromSeconds(61),
                [
                    new PeerHealth("0x0000000A", "pc-b", PeerKind.Legacy, PeerState.Connected, PeerDirection.Inbound, "10.0.0.2:51234"),
                    new PeerHealth("0x0000000B", "pc-b", PeerKind.Legacy, PeerState.Degraded, PeerDirection.Outbound, null),
                ],
                [new MatrixSlotHealth(1, 0, "0x0000000A", "pc-b")],
                new RouterCounters(1, 2, 3, 4, 5, 6, 7, 8),
                CommittedSwitches: 9,
                RefusedSwitchAttempts: 10,
                Links:
                [
                    new LinkHealth("pc-c", "Legacy", LinkPhase.Backoff, LinkErrorKind.NameResolution,
                        new DateTimeOffset(2026, 10, 11, 12, 0, 0, TimeSpan.Zero), 40),
                    new LinkHealth("pc-b", "Legacy", LinkPhase.Up, null,
                        new DateTimeOffset(2026, 10, 11, 21, 30, 0, TimeSpan.Zero), 0),
                ],
                Process: new AgentProcess(4242, new DateTimeOffset(2026, 10, 11, 21, 0, 0, TimeSpan.Zero)));
            new HealthReporter(() => snapshot, factory.CreateLogger<HealthReporter>(), TimeSpan.FromHours(1)).Report();
        });

        var events = DiagEvents();
        var health = events.Single(e => IdOf(e) == KvmLogEvents.HealthSnapshot.Id);
        LevelOf(health).ShouldBe("Information");
        var p = Props(health);
        p.GetProperty("UptimeSeconds").GetInt64().ShouldBe(61);
        p.GetProperty("SelfId").GetString().ShouldBe("0xA0000001");
        p.GetProperty("PeerCount").GetInt32().ShouldBe(2);
        p.GetProperty("RoutedOut").GetInt64().ShouldBe(3);
        p.GetProperty("SendFailures").GetInt64().ShouldBe(8);
        p.GetProperty("CommittedSwitches").GetInt64().ShouldBe(9);
        var peers = p.GetProperty("Peers");
        peers.GetArrayLength().ShouldBe(2);
        peers[0].GetProperty("Id").GetString().ShouldBe("0x0000000A");
        peers[0].GetProperty("Name").GetString().ShouldBe("pc-b");
        peers[0].GetProperty("State").GetString().ShouldBe("Connected");
        peers[0].GetProperty("Direction").GetString().ShouldBe("Inbound");
        peers[0].GetProperty("Endpoint").GetString().ShouldBe("10.0.0.2:51234");
        p.TryGetProperty("Matrix", out _).ShouldBeFalse();
        p.GetProperty("LinksDown").GetInt32().ShouldBe(1);
        var links = p.GetProperty("Links");
        links.GetArrayLength().ShouldBe(2);
        links[0].GetProperty("Target").GetString().ShouldBe("pc-c");
        links[0].GetProperty("Phase").GetString().ShouldBe("Backoff");
        links[0].GetProperty("Error").GetString().ShouldBe("NameResolution");
        links[0].GetProperty("Attempts").GetInt32().ShouldBe(40);
        DateTimeOffset.Parse(links[0].GetProperty("Since").GetString()!, System.Globalization.CultureInfo.InvariantCulture)
            .ShouldBe(new DateTimeOffset(2026, 10, 11, 12, 0, 0, TimeSpan.Zero));
        links[1].GetProperty("Phase").GetString().ShouldBe("Up");
        p.GetProperty("ProcessId").GetInt32().ShouldBe(4242);
        DateTimeOffset.Parse(p.GetProperty("ProcessStartedAt").GetString()!, System.Globalization.CultureInfo.InvariantCulture)
            .ShouldBe(new DateTimeOffset(2026, 10, 11, 21, 0, 0, TimeSpan.Zero));

        // The matrix has its own line (#16), ahead of the snapshot.
        var matrix = events.Single(e => IdOf(e) == KvmLogEvents.MatrixLayout.Id);
        LevelOf(matrix).ShouldBe("Information");
        events.IndexOf(matrix).ShouldBeLessThan(events.IndexOf(health));
        Props(matrix).GetProperty("SlotCount").GetInt32().ShouldBe(1);
        var slot = Props(matrix).GetProperty("Matrix")[0];
        slot.GetProperty("X").GetInt32().ShouldBe(1);
        slot.GetProperty("Y").GetInt32().ShouldBe(0);
        slot.GetProperty("Id").GetString().ShouldBe("0x0000000A");
        slot.GetProperty("Name").GetString().ShouldBe("pc-b");

        var duplicate = events.Single(e => IdOf(e) == KvmLogEvents.DuplicatePeerSessions.Id);
        LevelOf(duplicate).ShouldBe("Warning");
        Props(duplicate).GetProperty("Name").GetString().ShouldBe("pc-b");
        Props(duplicate).GetProperty("SessionCount").GetInt32().ShouldBe(2);
        Props(duplicate).GetProperty("Sessions").GetArrayLength().ShouldBe(2);
        Props(duplicate).GetProperty("Sessions")[1].GetProperty("State").GetString().ShouldBe("Degraded");
    }

    [Fact]
    public void DiagFiles_AreKeptForTwoWeeks_AndOlderOnesAreDeleted()
    {
        // 7 files used to keep about 3.5 days at the old volume (#16). Days 1
        // to 12 back stay clear of the 14-day edge even across midnight.
        var today = DateTime.Now.Date;
        int[] recent = [.. Enumerable.Range(1, 12)];
        int[] old = [16, 40];
        foreach (var daysBack in recent.Concat(old))
        {
            File.WriteAllText(DiagPath(today.AddDays(-daysBack)), "{}\n");
        }

        Run(new DiagnosticsOptions(), factory =>
            factory.CreateLogger("OtakKvm.Test").LogDebug("Marker-debug"));

        foreach (var daysBack in recent)
        {
            File.Exists(DiagPath(today.AddDays(-daysBack))).ShouldBeTrue($"{daysBack} day(s) back");
        }

        foreach (var daysBack in old)
        {
            File.Exists(DiagPath(today.AddDays(-daysBack))).ShouldBeFalse($"{daysBack} day(s) back");
        }
    }

    [Fact]
    public void DiagFiles_StopAtRetainedFileCount_EvenInsideRetainedDays()
    {
        var today = DateTime.Now.Date;
        for (var daysBack = 1; daysBack <= 5; daysBack++)
        {
            File.WriteAllText(DiagPath(today.AddDays(-daysBack)), "{}\n");
        }

        Run(new DiagnosticsOptions { RetainedFileCount = 3 }, factory =>
            factory.CreateLogger("OtakKvm.Test").LogDebug("Marker-debug"));

        // Today's file and the two newest before it.
        DiagFiles().Length.ShouldBe(3);
        File.Exists(DiagPath(today.AddDays(-2))).ShouldBeTrue();
        File.Exists(DiagPath(today.AddDays(-3))).ShouldBeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RetainedDaysOfZeroOrLess_CountsAsOneDay(int retainedDays)
    {
        var today = DateTime.Now.Date;
        File.WriteAllText(DiagPath(today.AddDays(-2)), "{}\n");

        Run(new DiagnosticsOptions { RetainedDays = retainedDays }, factory =>
            factory.CreateLogger("OtakKvm.Test").LogDebug("Marker-debug"));

        File.Exists(DiagPath(today.AddDays(-2))).ShouldBeFalse();
        DiagEvents().ShouldContain(e => e.GetProperty("RenderedMessage").GetString() == "Marker-debug");
    }

    [Fact]
    public void ServiceLogs_AreKeptForTwoWeeks()
    {
        var today = DateTime.Now.Date;
        for (var daysBack = 1; daysBack <= 15; daysBack++)
        {
            File.WriteAllText(ServiceLogPath(today.AddDays(-daysBack)), "x\n");
        }

        Run(new DiagnosticsOptions(), factory =>
            factory.CreateLogger("OtakKvm.Test").LogInformation("Marker-info"));

        // 14 files, today's included: the 13 days before it survive.
        File.Exists(ServiceLogPath(today.AddDays(-13))).ShouldBeTrue();
        File.Exists(ServiceLogPath(today.AddDays(-14))).ShouldBeFalse();
        File.Exists(ServiceLogPath(today.AddDays(-15))).ShouldBeFalse();
        Directory.EnumerateFiles(_dir, "service-*.log").Count().ShouldBe(DiagnosticsLogging.MainLogRetainedFileCount);
    }

    [Fact]
    public void EveryDiagLine_IsOneSelfContainedJsonObject()
    {
        Run(new DiagnosticsOptions(), factory =>
        {
            var log = factory.CreateLogger("OtakKvm.Test");
            log.LogDebug("first {A}", 1);
            log.LogWarning(new InvalidOperationException("multi\nline"), "second {B}", "x\ny");
        });

        var lines = DiagFiles().SelectMany(f => File.ReadAllLines(f)).Where(l => l.Length > 0).ToArray();
        lines.Length.ShouldBe(2);
        lines.ShouldAllBe(l => l.StartsWith('{') && l.EndsWith('}'));
        lines.Select(l => ParseLine(l).GetProperty("Timestamp").GetString()).ShouldAllBe(t => !string.IsNullOrEmpty(t));
    }
}
