using System.Diagnostics;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The health snapshot line (9001), the matrix line (9007), the
/// duplicate-session warning (9004), failure isolation (9002) and the
/// periodic loop's lifecycle.
/// </summary>
public sealed class HealthReporterTests
{
    private static readonly MachineId Self = new(0xA0000001u);
    private static readonly TimeSpan LongInterval = TimeSpan.FromHours(1);

    private static PeerHealth Peer(string id, string name, PeerState state = PeerState.Connected,
        PeerDirection direction = PeerDirection.Inbound) =>
        new(id, name, PeerKind.Legacy, state, direction, "10.0.0.2:51234");

    private static HealthSnapshot Snapshot(params PeerHealth[] peers) => new(
        Self,
        Self,
        TimeSpan.FromSeconds(125.9),
        peers,
        [new MatrixSlotHealth(0, 0, "0xA0000001", null)],
        new RouterCounters(1, 2, 3, 4, 5, 6, 7, 8, StalledSkipped: 11),
        CommittedSwitches: 9,
        RefusedSwitchAttempts: 10,
        Links:
        [
            new LinkHealth("pc-c", "Legacy", LinkPhase.Backoff, LinkErrorKind.Timeout, DateTimeOffset.UnixEpoch, 5),
            new LinkHealth("pc-d", "Legacy", LinkPhase.Connecting, null, DateTimeOffset.UnixEpoch, 1),
            new LinkHealth("pc-a", "Legacy", LinkPhase.Up, null, DateTimeOffset.UnixEpoch, 0),
        ],
        Process: new AgentProcess(4242, new DateTimeOffset(2026, 10, 11, 21, 0, 0, TimeSpan.Zero)));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(15))
            {
                throw new TimeoutException("Condition not reached within 15 s.");
            }

            await Task.Delay(10);
        }
    }

    [Fact]
    public void Report_WritesOneInformationLineCarryingEveryCounter()
    {
        var log = new DiagnosticLogCapture<HealthReporter>();
        var reporter = new HealthReporter(
            () => Snapshot(Peer("0x0000000A", "pc-a"), Peer("0x0000000B", "pc-b")), log, LongInterval);

        reporter.Report();

        var line = log.WithId(KvmLogEvents.HealthSnapshot.Id).ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Information);
        line.EventId.Name.ShouldBe(nameof(KvmLogEvents.HealthSnapshot));
        line.Prop<long>("UptimeSeconds").ShouldBe(125);
        line.Prop<MachineId>("SelfId").ShouldBe(Self);
        line.Prop<MachineId>("ActiveMachine").ShouldBe(Self);
        line.Prop<int>("PeerCount").ShouldBe(2);
        line.Prop<int>("OccupiedSlots").ShouldBe(1);
        line.Prop<long>("RoutedIn").ShouldBe(1);
        line.Prop<long>("RoutedLocal").ShouldBe(2);
        line.Prop<long>("RoutedOut").ShouldBe(3);
        line.Prop<long>("EchoDropped").ShouldBe(4);
        line.Prop<long>("UnknownTargetDropped").ShouldBe(5);
        line.Prop<long>("DeliveredLocal").ShouldBe(6);
        line.Prop<long>("DeliveryFailures").ShouldBe(7);
        line.Prop<long>("SendFailures").ShouldBe(8);
        line.Prop<long>("StalledSkipped").ShouldBe(11);
        line.Prop<long>("CommittedSwitches").ShouldBe(9);
        line.Prop<long>("RefusedSwitchAttempts").ShouldBe(10);
        // MEL keeps the destructuring marker in the key; Serilog strips it.
        line.Prop<IReadOnlyList<PeerHealth>>("@Peers").Select(p => p.Name).ShouldBe(["pc-a", "pc-b"]);
        line.Properties.ContainsKey("@Matrix").ShouldBeFalse();
        line.Message.ShouldContain("uptime=125s");
        line.Prop<int>("LinksDown").ShouldBe(2);
        line.Prop<IReadOnlyList<LinkHealth>>("@Links").Select(l => l.Target).ShouldBe(["pc-c", "pc-d", "pc-a"]);
        line.Prop<int>("ProcessId").ShouldBe(4242);
        line.Prop<DateTimeOffset>("ProcessStartedAt").ShouldBe(new DateTimeOffset(2026, 10, 11, 21, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Report_LogsTheMatrixOnItsOwnLineBeforeTheFirstSnapshot()
    {
        var log = new DiagnosticLogCapture<HealthReporter>();
        var reporter = new HealthReporter(() => Snapshot(), log, LongInterval);

        reporter.Report();

        log.Entries.Select(e => e.EventId.Id).ShouldBe([KvmLogEvents.MatrixLayout.Id, KvmLogEvents.HealthSnapshot.Id]);
        var matrix = log.WithId(KvmLogEvents.MatrixLayout.Id).ShouldHaveSingleItem();
        matrix.Level.ShouldBe(LogLevel.Information);
        matrix.EventId.Name.ShouldBe(nameof(KvmLogEvents.MatrixLayout));
        matrix.Prop<int>("SlotCount").ShouldBe(1);
        matrix.Prop<IReadOnlyList<MatrixSlotHealth>>("@Matrix").ShouldHaveSingleItem().Id.ShouldBe("0xA0000001");
    }

    [Fact]
    public void Report_DoesNotRepeatAnUnchangedMatrix()
    {
        // Every collection builds a new list with equal slots, as the
        // worker's does.
        var log = new DiagnosticLogCapture<HealthReporter>();
        var reporter = new HealthReporter(() => Snapshot(), log, LongInterval);

        reporter.Report();
        reporter.Report();
        reporter.Report();

        log.WithId(KvmLogEvents.MatrixLayout.Id).Count.ShouldBe(1);
        log.WithId(KvmLogEvents.HealthSnapshot.Id).Count.ShouldBe(3);
    }

    [Fact]
    public void Report_LogsTheMatrixAgainBeforeTheSnapshotThatSeesItChange()
    {
        var self = new MatrixSlotHealth(0, 0, "0xA0000001", null);
        var peer = new MatrixSlotHealth(1, 0, "0x0000000A", null);
        MatrixSlotHealth[][] layouts =
        [
            [self],
            [self, peer],
            [self, peer],
            [self, peer with { Name = "pc-a" }],
            [self, peer with { X = 0, Y = 1, Name = "pc-a" }],
            [self],
        ];
        var next = 0;
        var log = new DiagnosticLogCapture<HealthReporter>();
        var reporter = new HealthReporter(
            () => Snapshot() with { Matrix = [.. layouts[next++]] }, log, LongInterval);

        for (var i = 0; i < layouts.Length; i++)
        {
            reporter.Report();
        }

        int matrixId = KvmLogEvents.MatrixLayout.Id, healthId = KvmLogEvents.HealthSnapshot.Id;
        log.Entries.Select(e => e.EventId.Id).ShouldBe(
        [
            matrixId, healthId,
            matrixId, healthId,
            healthId,
            matrixId, healthId,
            matrixId, healthId,
            matrixId, healthId,
        ]);
        log.WithId(matrixId).Select(e => e.Prop<int>("SlotCount")).ShouldBe([1, 2, 2, 2, 1]);
        log.WithId(matrixId)[3].Prop<IReadOnlyList<MatrixSlotHealth>>("@Matrix")[1].Y.ShouldBe(1);
    }

    [Fact]
    public void Report_WithDistinctNames_RaisesNoDuplicateWarning()
    {
        var log = new DiagnosticLogCapture<HealthReporter>();
        var reporter = new HealthReporter(
            () => Snapshot(Peer("0x0000000A", "pc-a"), Peer("0x0000000B", "pc-b")), log, LongInterval);

        reporter.Report();

        log.WithId(KvmLogEvents.DuplicatePeerSessions.Id).ShouldBeEmpty();
        log.Entries.ShouldAllBe(e => e.Level < LogLevel.Warning);
    }

    [Fact]
    public void Report_WithTwoLiveSessionsOfOneMachine_WarnsOncePerGroupWithBothSessions()
    {
        var log = new DiagnosticLogCapture<HealthReporter>();
        var reporter = new HealthReporter(
            () => Snapshot(
                Peer("0x0000000A", "PC-B", direction: PeerDirection.Inbound),
                Peer("0x0000000B", "pc-b", direction: PeerDirection.Outbound),
                Peer("0x0000000C", "pc-c"),
                Peer("0x0000000D", "pc-c"),
                Peer("0x0000000E", "pc-d")),
            log,
            LongInterval);

        reporter.Report();

        var warnings = log.WithId(KvmLogEvents.DuplicatePeerSessions.Id);
        warnings.Count.ShouldBe(2);
        warnings.ShouldAllBe(w => w.Level == LogLevel.Warning);
        var pcB = warnings.Single(w => w.Prop<string>("Name") == "PC-B");
        pcB.Prop<int>("SessionCount").ShouldBe(2);
        pcB.Prop<IReadOnlyList<PeerHealth>>("@Sessions").Select(s => s.Direction)
            .ShouldBe([PeerDirection.Inbound, PeerDirection.Outbound]);
        warnings.Single(w => w.Prop<string>("Name") == "pc-c").Prop<int>("SessionCount").ShouldBe(2);
    }

    [Fact]
    public void Report_WithALostTwin_DoesNotWarn()
    {
        var log = new DiagnosticLogCapture<HealthReporter>();
        var reporter = new HealthReporter(
            () => Snapshot(Peer("0x0000000A", "pc-b", PeerState.Lost), Peer("0x0000000B", "pc-b")),
            log,
            LongInterval);

        reporter.Report();

        log.WithId(KvmLogEvents.DuplicatePeerSessions.Id).ShouldBeEmpty();
    }

    [Fact]
    public void Report_WhenCollectionThrows_LogsAWarningInsteadOfThrowing()
    {
        var log = new DiagnosticLogCapture<HealthReporter>();
        var reporter = new HealthReporter(
            () => throw new InvalidOperationException("router is gone"), log, LongInterval);

        reporter.Report();

        var failure = log.WithId(KvmLogEvents.HealthSnapshotFailed.Id).ShouldHaveSingleItem();
        failure.Level.ShouldBe(LogLevel.Warning);
        failure.Exception.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("router is gone");
        log.WithId(KvmLogEvents.HealthSnapshot.Id).ShouldBeEmpty();
    }

    [Fact]
    public void Report_RunsTheBeforeHookBeforeCollecting()
    {
        var order = new List<string>();
        var log = new DiagnosticLogCapture<HealthReporter>();
        var reporter = new HealthReporter(
            () =>
            {
                order.Add("collect");
                return Snapshot();
            },
            log,
            LongInterval,
            beforeSnapshot: () => order.Add("before"));

        reporter.Report();

        order.ShouldBe(["before", "collect"]);
    }

    [Fact]
    public async Task Start_WritesTheFirstSnapshotAtOnceAndThenKeepsGoing()
    {
        var log = new DiagnosticLogCapture<HealthReporter>();
        var reporter = new HealthReporter(() => Snapshot(), log, TimeSpan.FromMilliseconds(20));

        reporter.Start();
        try
        {
            await WaitUntilAsync(() => log.WithId(KvmLogEvents.HealthSnapshot.Id).Count >= 3);
        }
        finally
        {
            await reporter.DisposeAsync();
        }

        log.WithId(KvmLogEvents.HealthSnapshot.Id).Count.ShouldBeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task Start_WithALongInterval_StillLogsTheFirstSnapshotImmediately()
    {
        var log = new DiagnosticLogCapture<HealthReporter>();
        var reporter = new HealthReporter(() => Snapshot(), log, LongInterval);

        reporter.Start();
        try
        {
            await WaitUntilAsync(() => log.WithId(KvmLogEvents.HealthSnapshot.Id).Count == 1);
        }
        finally
        {
            await reporter.DisposeAsync();
        }

        log.WithId(KvmLogEvents.HealthSnapshot.Id).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task DisposeAsync_StopsTheLoop()
    {
        var collects = 0;
        var log = new DiagnosticLogCapture<HealthReporter>();
        var reporter = new HealthReporter(
            () =>
            {
                Interlocked.Increment(ref collects);
                return Snapshot();
            },
            log,
            TimeSpan.FromMilliseconds(10));
        reporter.Start();
        await WaitUntilAsync(() => Volatile.Read(ref collects) >= 2);

        await reporter.DisposeAsync();
        var atDispose = Volatile.Read(ref collects);
        await Task.Delay(120);

        Volatile.Read(ref collects).ShouldBe(atDispose);
    }

    [Fact]
    public async Task Loop_SurvivesACollectionFailure()
    {
        var collects = 0;
        var log = new DiagnosticLogCapture<HealthReporter>();
        var reporter = new HealthReporter(
            () =>
            {
                var n = Interlocked.Increment(ref collects);
                return n == 1 ? throw new InvalidOperationException("first one fails") : Snapshot();
            },
            log,
            TimeSpan.FromMilliseconds(15));

        reporter.Start();
        try
        {
            await WaitUntilAsync(() => log.WithId(KvmLogEvents.HealthSnapshot.Id).Count >= 2);
        }
        finally
        {
            await reporter.DisposeAsync();
        }

        log.WithId(KvmLogEvents.HealthSnapshotFailed.Id).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Start_TwiceIsRejected()
    {
        var reporter = new HealthReporter(() => Snapshot(), new DiagnosticLogCapture<HealthReporter>(), LongInterval);
        reporter.Start();
        try
        {
            Should.Throw<InvalidOperationException>(reporter.Start);
        }
        finally
        {
            await reporter.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_WithoutStart_AndTwice_IsHarmless()
    {
        var reporter = new HealthReporter(() => Snapshot(), new DiagnosticLogCapture<HealthReporter>(), LongInterval);

        await reporter.DisposeAsync();
        await reporter.DisposeAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Constructor_RejectsANonPositiveInterval(int seconds)
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => new HealthReporter(
                () => Snapshot(), new DiagnosticLogCapture<HealthReporter>(), TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Constructor_RejectsMissingDependencies()
    {
        var log = new DiagnosticLogCapture<HealthReporter>();

        Should.Throw<ArgumentNullException>(() => new HealthReporter(null!, log, LongInterval));
        Should.Throw<ArgumentNullException>(() => new HealthReporter(() => Snapshot(), null!, LongInterval));
    }
}
