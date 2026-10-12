using System.Net;
using System.Net.Sockets;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// The endpoint a reconnector starts from (<see cref="LegacyReconnectorOptions.InitialWinner"/>,
/// <see cref="LegacyReconnectorOptions.InitialAddress"/>) and the one it
/// reports when it changes (<see cref="LegacyReconnectorOptions.WinnerChanged"/>),
/// which together carry the winner across a service restart.
/// </summary>
public sealed class LegacyReconnectorRememberedEndpointTests : IAsyncDisposable
{
    private const string Code = "1234567890ABCDEF";

    private static readonly LegacyPeerContext ClientCtx = new(
        new MachineId(0xAAAA1111u), "HOST-A", Code, new SystemClock());

    private readonly LegacyTcpServer _server;
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(60));

    public LegacyReconnectorRememberedEndpointTests()
    {
        _server = new LegacyTcpServer(
            new LegacyPeerContext(new MachineId(0xBBBB2222u), "HOST-B", Code, new SystemClock()),
            new IPEndPoint(IPAddress.Loopback, 0));
        _server.Start();
    }

    private int LivePort => _server.LocalEndPoint.Port;

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        _cts.Dispose();
    }

    [Fact]
    public async Task RememberedWinner_LeadsTheFirstRound()
    {
        var deadPort = DeadPort();
        var log = new ListLogger();
        var connected = new SemaphoreSlim(0);

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1",
            [new LegacyConnectionCandidate(deadPort, MwbCompat.Garage), new LegacyConnectionCandidate(LivePort, MwbCompat.Garage)],
            compat => ClientCtx with { Compat = compat },
            (_, _) => Release(connected),
            log,
            new LegacyReconnectorOptions
            {
                Random = () => 0.5,
                InitialWinner = new LegacyConnectionCandidate(LivePort, MwbCompat.Garage),
            });
        reconnector.Start();
        await connected.WaitAsync(_cts.Token);

        // Without the remembered winner the dead first candidate is dialled first.
        log.WithId(1011)[0].Prop<int>("Port").ShouldBe(LivePort);
        log.WithId(1012).ShouldBeEmpty();
    }

    [Fact]
    public async Task RememberedWinner_TheCandidatesNoLongerOffer_IsIgnored()
    {
        var deadPort = DeadPort();
        var log = new ListLogger();
        var connected = new SemaphoreSlim(0);

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1",
            [new LegacyConnectionCandidate(LivePort, MwbCompat.Garage)],
            compat => ClientCtx with { Compat = compat },
            (_, _) => Release(connected),
            log,
            new LegacyReconnectorOptions
            {
                Random = () => 0.5,
                InitialWinner = new LegacyConnectionCandidate(deadPort, MwbCompat.Garage),
            });
        reconnector.Start();
        await connected.WaitAsync(_cts.Token);

        log.WithId(1011).ShouldAllBe(e => (int)e.Props["Port"]! == LivePort);
        log.WithId(1012).ShouldBeEmpty();
    }

    [Fact]
    public async Task RememberedAddress_IsTheFallbackWhenTheFirstLookupFails()
    {
        var log = new ListLogger();
        var connected = new SemaphoreSlim(0);

        await using var reconnector = new LegacyReconnector(
            "peer-pc", LivePort, ClientCtx,
            (_, _) => Release(connected),
            log,
            new LegacyReconnectorOptions
            {
                Random = () => 0.5,
                InitialAddress = IPAddress.Loopback,
                Resolver = (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)),
            });
        reconnector.Start();
        await connected.WaitAsync(_cts.Token);

        log.WithId(1026).ShouldHaveSingleItem().Prop<string>("Fallback").ShouldBe("127.0.0.1");
        log.WithId(1013).ShouldHaveSingleItem().Prop<string>("Address").ShouldBe("127.0.0.1");
    }

    [Fact]
    public async Task WinnerChanged_ReportsANewEndpointOnce()
    {
        var reports = new List<(LegacyConnectionCandidate Candidate, IPAddress Address)>();
        var connected = new SemaphoreSlim(0);

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", LivePort, ClientCtx,
            (_, _) => Release(connected),
            new ListLogger(),
            new LegacyReconnectorOptions
            {
                Random = () => 0.5,
                WinnerChanged = (candidate, address) =>
                {
                    lock (reports)
                    {
                        reports.Add((candidate, address));
                    }
                },
            });
        reconnector.Start();
        await connected.WaitAsync(_cts.Token);

        // A second session on the same endpoint has nothing new to report.
        var serverSide = await _server.AcceptedPeers.ReadAsync(_cts.Token);
        await serverSide.DisposeAsync();
        reconnector.NotifyNetworkResume();
        await connected.WaitAsync(_cts.Token);

        lock (reports)
        {
            reports.ShouldHaveSingleItem().ShouldBe(
                (new LegacyConnectionCandidate(LivePort, MwbCompat.Garage), IPAddress.Loopback));
        }
    }

    [Fact]
    public async Task WinnerChanged_IsQuietWhenTheRememberedEndpointWinsAgain()
    {
        var reports = 0;
        var connected = new SemaphoreSlim(0);

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", LivePort, ClientCtx,
            (_, _) => Release(connected),
            new ListLogger(),
            new LegacyReconnectorOptions
            {
                Random = () => 0.5,
                InitialWinner = new LegacyConnectionCandidate(LivePort, MwbCompat.Garage),
                InitialAddress = IPAddress.Loopback,
                WinnerChanged = (_, _) => Interlocked.Increment(ref reports),
            });
        reconnector.Start();
        await connected.WaitAsync(_cts.Token);

        Volatile.Read(ref reports).ShouldBe(0);
    }

    [Fact]
    public async Task WinnerChanged_ReportsAMovedAddress_EvenWhenTheCandidateIsTheSame()
    {
        IPAddress? reported = null;
        var connected = new SemaphoreSlim(0);

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", LivePort, ClientCtx,
            (_, _) => Release(connected),
            new ListLogger(),
            new LegacyReconnectorOptions
            {
                Random = () => 0.5,
                InitialWinner = new LegacyConnectionCandidate(LivePort, MwbCompat.Garage),
                InitialAddress = IPAddress.Parse("192.0.2.1"),
                WinnerChanged = (_, address) => Volatile.Write(ref reported, address),
            });
        reconnector.Start();
        await connected.WaitAsync(_cts.Token);

        Volatile.Read(ref reported).ShouldBe(IPAddress.Loopback);
    }

    [Fact]
    public async Task WinnerChanged_ThatThrows_DoesNotCostTheSession()
    {
        var log = new ListLogger();
        var connected = new SemaphoreSlim(0);

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", LivePort, ClientCtx,
            (_, _) => Release(connected),
            log,
            new LegacyReconnectorOptions
            {
                Random = () => 0.5,
                WinnerChanged = (_, _) => throw new IOException("disk full"),
            });
        reconnector.Start();
        await connected.WaitAsync(_cts.Token);

        log.WithId(1013).ShouldHaveSingleItem();
        log.WithId(1015).ShouldBeEmpty();
        log.Entries.ShouldContain(e => e.Exception is IOException && e.Message.Contains("could not report its new endpoint"));
    }

    private static Task Release(SemaphoreSlim connected)
    {
        connected.Release();
        return Task.CompletedTask;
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
