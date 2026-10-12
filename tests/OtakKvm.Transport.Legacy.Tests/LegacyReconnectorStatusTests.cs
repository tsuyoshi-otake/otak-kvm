using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// The reconnector reports its connect cycle to the connection status
/// registry (#14), so a peer that is down shows up with the phase, the
/// reason and since when, instead of only in the log.
/// </summary>
public class LegacyReconnectorStatusTests
{
    private const string Code = "1234567890ABCDEF";

    private static readonly LegacyPeerContext ClientCtx = new(
        new MachineId(0xAAAA1111u), "HOST-A", Code, new SystemClock());

    [Fact]
    public async Task APeerWhoseNameDoesNotResolve_ShowsBackoff_NameResolution_AndSince()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var registry = new ConnectionStatusRegistry();
        var sink = registry.Register("peer-pc", "Legacy");
        var registeredAt = registry.Links[0].Since;

        await using var reconnector = new LegacyReconnector(
            "peer-pc", 15101, ClientCtx, (_, _) => Task.CompletedTask, new ListLogger(),
            new LegacyReconnectorOptions
            {
                Random = () => 0.5,
                Resolver = (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)),
                Status = sink,
            });
        reconnector.Start();

        await Until(() => registry.Links[0] is { Phase: LinkPhase.Backoff, NextRetryAt: not null }, cts.Token);
        var first = registry.Links[0];
        first.LastError!.Kind.ShouldBe(LinkErrorKind.NameResolution);
        first.Since.ShouldBe(registeredAt);
        first.Attempts.ShouldBe(1);
        first.LastSuccess.ShouldBeNull();
        (first.NextRetryAt!.Value - first.Since).ShouldBeGreaterThan(TimeSpan.Zero);

        // The next round fails the same way: the outage keeps its start.
        await Until(() => registry.Links[0] is { Attempts: 2, Phase: LinkPhase.Backoff, NextRetryAt: not null }, cts.Token);
        registry.Links[0].Since.ShouldBe(registeredAt);
        registry.Links[0].LastError!.Kind.ShouldBe(LinkErrorKind.NameResolution);
    }

    [Fact]
    public async Task ADeadPort_ShowsRefused()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var registry = new ConnectionStatusRegistry();

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", DeadPort(), ClientCtx, (_, _) => Task.CompletedTask, new ListLogger(),
            new LegacyReconnectorOptions { Random = () => 0.5, Status = registry.Register("127.0.0.1", "Legacy") });
        reconnector.Start();

        await Until(() => registry.Links[0].LastError is not null, cts.Token);
        registry.Links[0].LastError!.Kind.ShouldBe(LinkErrorKind.Refused);
    }

    [Fact]
    public async Task ASession_ReportsTheWholeCycle_UpThenDropped()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var clock = new SystemClock();
        await using var server = new LegacyTcpServer(
            new LegacyPeerContext(new MachineId(0xBBBB2222u), "HOST-B", Code, clock),
            new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var registry = new ConnectionStatusRegistry();
        var recording = new RecordingSink(registry.Register("127.0.0.1", "Legacy"));

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", server.LocalEndPoint.Port, ClientCtx, (_, _) => Task.CompletedTask, new ListLogger(),
            new LegacyReconnectorOptions { Random = () => 0.5, Status = recording });
        reconnector.Start();

        await Until(() => registry.Links[0].IsUp, cts.Token);
        var up = registry.Links[0];
        up.LastSuccess.ShouldBe(up.Since);
        up.LastError.ShouldBeNull();

        var serverSide = await server.AcceptedPeers.ReadAsync(cts.Token);
        await serverSide.DisposeAsync();
        await Until(() => recording.Calls.Contains("BackingOff"), cts.Token);

        var down = registry.Links[0];
        down.LastError!.Kind.ShouldBe(LinkErrorKind.Dropped);
        down.LastSuccess.ShouldBe(up.LastSuccess);
        down.Since.ShouldBeGreaterThanOrEqualTo(up.Since);
        recording.Calls.Take(6).ShouldBe(
            ["Resolving", "Connecting", "Handshaking", "Connected", "Dropped", "BackingOff"]);
    }

    [Fact]
    public async Task APeerThatRefusesTheHandshake_ReportsHandshakeThenBackoff()
    {
        // Accepts TCP and hangs up at once: reachable, but no MWB session.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var acceptLoop = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(cts.Token);
            }
        });

        var registry = new ConnectionStatusRegistry();
        var recording = new RecordingSink(registry.Register("127.0.0.1", "Legacy"));
        await using (var reconnector = new LegacyReconnector(
            "127.0.0.1", port, ClientCtx, (_, _) => Task.CompletedTask, new ListLogger(),
            new LegacyReconnectorOptions { Random = () => 0.5, Status = recording }))
        {
            reconnector.Start();
            await Until(() => recording.Calls.Contains("BackingOff"), cts.Token);
        }

        recording.Calls.Take(5).ShouldBe(["Resolving", "Connecting", "Handshaking", "Failed:Handshake", "BackingOff"]);
        registry.Links[0].LastError!.Kind.ShouldBe(LinkErrorKind.Handshake);

        await cts.CancelAsync();
        listener.Stop();
        await Should.ThrowAsync<OperationCanceledException>(() => acceptLoop);
    }

    [Fact]
    public async Task ASessionTheBridgeRefuses_IsAFailedAttempt()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var clock = new SystemClock();
        await using var server = new LegacyTcpServer(
            new LegacyPeerContext(new MachineId(0xBBBB2222u), "HOST-B", Code, clock),
            new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        var registry = new ConnectionStatusRegistry();
        var recording = new RecordingSink(registry.Register("127.0.0.1", "Legacy"));

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1", server.LocalEndPoint.Port, ClientCtx,
            (_, _) => throw new InvalidOperationException("rejected by the bridge"),
            new ListLogger(),
            new LegacyReconnectorOptions { Random = () => 0.5, Status = recording });
        reconnector.Start();

        await Until(() => recording.Calls.Contains("BackingOff"), cts.Token);

        recording.Calls.Take(6).ShouldBe(
            ["Resolving", "Connecting", "Handshaking", "Connected", "Failed:Other", "BackingOff"]);
        var link = registry.Links[0];
        link.IsUp.ShouldBeFalse();
        link.LastError!.Message.ShouldBe("rejected by the bridge");
        link.LastSuccess.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("Other", LinkErrorKind.Other)]
    [InlineData("NameResolution", LinkErrorKind.NameResolution)]
    [InlineData("Unreachable", LinkErrorKind.Unreachable)]
    [InlineData("Timeout", LinkErrorKind.Timeout)]
    [InlineData("Refused", LinkErrorKind.Refused)]
    [InlineData("Handshake", LinkErrorKind.Handshake)]
    public void ToLinkError_KeepsTheStage(string reason, LinkErrorKind expected)
    {
        LegacyReconnector.ToLinkError(Enum.Parse<LegacyConnectFailure>(reason)).ShouldBe(expected);
    }

    private static int DeadPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static async Task Until(Func<bool> condition, CancellationToken ct)
    {
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), ct);
        }
    }

    /// <summary>Passes every report on and keeps the order they came in.</summary>
    private sealed class RecordingSink(ILinkStatusSink inner) : ILinkStatusSink
    {
        private readonly ConcurrentQueue<string> _calls = new();

        public IReadOnlyList<string> Calls => [.. _calls];

        public void Resolving() => Record("Resolving", inner.Resolving);

        public void Connecting() => Record("Connecting", inner.Connecting);

        public void Handshaking() => Record("Handshaking", inner.Handshaking);

        public void Connected() => Record("Connected", inner.Connected);

        public void Failed(LinkErrorKind kind, string message) => Record($"Failed:{kind}", () => inner.Failed(kind, message));

        public void Dropped(string message) => Record("Dropped", () => inner.Dropped(message));

        public void BackingOff(TimeSpan delay) => Record("BackingOff", () => inner.BackingOff(delay));

        private void Record(string call, Action forward)
        {
            forward();
            _calls.Enqueue(call);
        }
    }
}
