using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Service.Tests;

public sealed class LegacyEndpointHistoryTests : IDisposable
{
    private const string Code = "1234567890ABCDEF";

    private readonly string _root;
    private readonly string _path;

    public LegacyEndpointHistoryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "otak-kvm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _path = Path.Combine(_root, "legacy-endpoints.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    [Fact]
    public void Record_SurvivesARestart()
    {
        var linkLocal = IPAddress.Parse("fe80::1%25");
        new LegacyEndpointHistory(_path).Record(
            "peer-pc", new LegacyConnectionCandidate(15101, MwbCompat.PowerToysSalted), linkLocal);

        var reloaded = new LegacyEndpointHistory(_path).Get("peer-pc");

        reloaded.ShouldNotBeNull();
        reloaded.Candidate.ShouldBe(new LegacyConnectionCandidate(15101, MwbCompat.PowerToysSalted));
        reloaded.Address.ShouldBe(linkLocal);
        reloaded.Address.ScopeId.ShouldBe(25);
    }

    [Fact]
    public void Get_IgnoresTheCaseAndSpacingOfTheHost()
    {
        var history = new LegacyEndpointHistory(_path);
        history.Record("Peer-PC ", new LegacyConnectionCandidate(15101, MwbCompat.Garage), IPAddress.Parse("192.0.2.10"));

        history.Get("peer-pc").ShouldNotBeNull();
        history.Get("other-pc").ShouldBeNull();
    }

    [Fact]
    public void MissingFile_StartsEmpty_AndIsNotCreatedUntilSomethingConnects()
    {
        var history = new LegacyEndpointHistory(_path);

        history.Get("peer-pc").ShouldBeNull();
        File.Exists(_path).ShouldBeFalse();
    }

    [Fact]
    public void Record_TheSameEndpointAgain_DoesNotRewriteTheFile()
    {
        var history = new LegacyEndpointHistory(_path);
        var candidate = new LegacyConnectionCandidate(15101, MwbCompat.Garage);
        history.Record("peer-pc", candidate, IPAddress.Parse("192.0.2.10"));
        File.Delete(_path);

        history.Record("peer-pc", candidate, IPAddress.Parse("192.0.2.10"));
        File.Exists(_path).ShouldBeFalse();

        history.Record("peer-pc", candidate, IPAddress.Parse("192.0.2.11"));
        File.Exists(_path).ShouldBeTrue();
        File.Exists(_path + ".tmp").ShouldBeFalse();
    }

    [Fact]
    public void CorruptFile_StartsEmptyAndSaysSo()
    {
        File.WriteAllText(_path, "{ this is not json");
        var log = new DiagnosticLogCapture<LegacyEndpointHistory>();

        var history = new LegacyEndpointHistory(_path, log);

        history.Get("peer-pc").ShouldBeNull();
        var warning = log.WithId(KvmLogEvents.ReconnectHistoryFailed.Id).ShouldHaveSingleItem();
        warning.Level.ShouldBe(LogLevel.Warning);
        warning.Prop<string>("Operation").ShouldBe("read");
        warning.Prop<string>("Path").ShouldBe(_path);
    }

    [Fact]
    public void UnusableEntries_AreSkippedAndCounted()
    {
        File.WriteAllText(_path, """
            {
              "Entries": [
                { "Host": "good-pc", "Port": 15101, "Compat": "PowerToys", "Address": "192.0.2.10" },
                { "Host": "bad-port", "Port": 0, "Compat": "PowerToys", "Address": "192.0.2.11" },
                { "Host": "bad-compat", "Port": 15101, "Compat": "Nope", "Address": "192.0.2.12" },
                { "Host": "numeric-compat", "Port": 15101, "Compat": "99", "Address": "192.0.2.14" },
                { "Host": "bad-address", "Port": 15101, "Compat": "Garage", "Address": "not-an-address" },
                { "Host": "", "Port": 15101, "Compat": "Garage", "Address": "192.0.2.13" }
              ]
            }
            """);
        var log = new DiagnosticLogCapture<LegacyEndpointHistory>();

        var history = new LegacyEndpointHistory(_path, log);

        history.Get("good-pc")!.Candidate.ShouldBe(new LegacyConnectionCandidate(15101, MwbCompat.PowerToys));
        history.Get("bad-port").ShouldBeNull();
        history.Get("bad-compat").ShouldBeNull();
        history.Get("numeric-compat").ShouldBeNull();
        history.Get("bad-address").ShouldBeNull();
        log.WithId(KvmLogEvents.ReconnectHistoryFailed.Id).ShouldHaveSingleItem().Prop<int>("Count").ShouldBe(5);
    }

    [Fact]
    public void UnwritableFile_IsLogged_AndTheRecordStaysForThisRun()
    {
        // A file where the folder should be: the write cannot succeed.
        var blocker = Path.Combine(_root, "not-a-folder");
        File.WriteAllText(blocker, string.Empty);
        var log = new DiagnosticLogCapture<LegacyEndpointHistory>();
        var history = new LegacyEndpointHistory(Path.Combine(blocker, "legacy-endpoints.json"), log);

        history.Record("peer-pc", new LegacyConnectionCandidate(15101, MwbCompat.Garage), IPAddress.Parse("192.0.2.10"));

        history.Get("peer-pc").ShouldNotBeNull();
        log.WithId(KvmLogEvents.ReconnectHistoryFailed.Id).ShouldHaveSingleItem().Prop<string>("Operation").ShouldBe("written");
    }

    [Fact]
    public void OptionsFor_StartsFromTheRememberedEndpoint_AndRecordsTheNextOne()
    {
        var history = new LegacyEndpointHistory(_path);
        history.Record("peer-pc", new LegacyConnectionCandidate(15101, MwbCompat.Garage), IPAddress.Parse("192.0.2.10"));

        var options = history.OptionsFor("peer-pc");
        options.InitialWinner.ShouldBe(new LegacyConnectionCandidate(15101, MwbCompat.Garage));
        options.InitialAddress.ShouldBe(IPAddress.Parse("192.0.2.10"));

        options.WinnerChanged!(new LegacyConnectionCandidate(15101, MwbCompat.PowerToysSalted), IPAddress.Parse("192.0.2.20"));
        var reloaded = new LegacyEndpointHistory(_path).Get("peer-pc")!;
        reloaded.Candidate.Compat.ShouldBe(MwbCompat.PowerToysSalted);
        reloaded.Address.ShouldBe(IPAddress.Parse("192.0.2.20"));

        history.OptionsFor("never-connected").InitialWinner.ShouldBeNull();
    }

    [Fact]
    public async Task Restart_FirstRoundLeadsWithTheCandidateThatWonBefore()
    {
        await using var server = new LegacyTcpServer(
            new LegacyPeerContext(new MachineId(0xBBBB2222u), "HOST-B", Code, new SystemClock()),
            new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var livePort = server.LocalEndPoint.Port;
        IReadOnlyList<LegacyConnectionCandidate> candidates =
        [
            new(DeadPort(), MwbCompat.Garage),
            new(livePort, MwbCompat.Garage),
        ];

        // Before the restart: the dead candidate is tried first and refuses.
        var before = await ConnectOnceAsync(new LegacyEndpointHistory(_path), candidates);
        before.WithId(KvmLogEvents.ReconnectCandidateRejected.Id).Count.ShouldBe(1);

        // After it: a new history (as a new service process builds) leads
        // with the winner, so nothing is rejected.
        var after = await ConnectOnceAsync(new LegacyEndpointHistory(_path), candidates);
        after.WithId(KvmLogEvents.ReconnectCandidateProbing.Id)[0].Prop<int>("Port").ShouldBe(livePort);
        after.WithId(KvmLogEvents.ReconnectCandidateRejected.Id).ShouldBeEmpty();
    }

    private static async Task<DiagnosticLogCapture<LegacyReconnector>> ConnectOnceAsync(
        LegacyEndpointHistory history, IReadOnlyList<LegacyConnectionCandidate> candidates)
    {
        var log = new DiagnosticLogCapture<LegacyReconnector>();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ctx = new LegacyPeerContext(new MachineId(0xAAAA1111u), "HOST-A", Code, new SystemClock());
        await using var reconnector = new LegacyReconnector(
            "127.0.0.1",
            candidates,
            compat => ctx with { Compat = compat },
            (_, _) =>
            {
                connected.TrySetResult();
                return Task.CompletedTask;
            },
            log,
            history.OptionsFor("127.0.0.1"));
        reconnector.Start();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(60));
        return log;
    }

    private static int DeadPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
