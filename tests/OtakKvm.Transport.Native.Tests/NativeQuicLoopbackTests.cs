#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Net;
using System.Net.Quic;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Quic;

namespace OtakKvm.Transport.Native.Tests;

public class NativeQuicLoopbackTests
{
    [Fact]
    public async Task ClientConnectsAndExchangesEvent()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            // libmsquic not available — treat as inconclusive skip.
            return;
        }

        using var serverCert = SelfSignedCertificate.Generate("CN=server-test");
        using var clientCert = SelfSignedCertificate.Generate("CN=client-test");

        var serverId = new MachineId(0xBBBB2222u);
        var clientId = new MachineId(0xAAAA1111u);

        await using var server = new NativeQuicServer(
            serverCert, serverId, "HOST-B",
            new IPEndPoint(IPAddress.Loopback, 0));
        await server.StartAsync();

        var port = server.LocalEndPoint!.Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var dialTask = NativeQuicClient.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, port),
            clientCert, clientId, "HOST-A",
            ct: cts.Token);
        var acceptTask = server.AcceptedPeers.ReadAsync(cts.Token).AsTask();

        await using var clientPeer = await dialTask;
        await using var serverPeer = await acceptTask;

        clientPeer.Id.ShouldBe(serverId);
        serverPeer.Id.ShouldBe(clientId);
        clientPeer.DisplayName.ShouldBe("HOST-B");
        serverPeer.DisplayName.ShouldBe("HOST-A");

        await clientPeer.SendAsync(
            new MouseMoveEvent
            {
                Origin = clientId,
                Target = MachineId.None,
                TimestampUnixNs = 42L,
                DeltaX = 0,
                DeltaY = 0,
                Absolute = true,
                VirtualX = 21000,
                VirtualY = 48000,
            },
            cts.Token);

        var received = await serverPeer.Incoming.ReadAsync(cts.Token);
        var m = received.ShouldBeOfType<MouseMoveEvent>();
        m.VirtualX.ShouldBe(21000);
        m.VirtualY.ShouldBe(48000);
        m.Origin.ShouldBe(clientId);
    }

    [Fact]
    public async Task SendAsync_NeverWaitsForTheStream_AndBoundsTheQueueByMergingMoves()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            return;
        }

        // Far more moves than the write pump can send while the loop runs:
        // the queue has to merge them instead of growing (#20).
        const int moves = 100_000;
        using var serverCert = SelfSignedCertificate.Generate("CN=server-test");
        using var clientCert = SelfSignedCertificate.Generate("CN=client-test");
        var serverId = new MachineId(0xBBBB2222u);
        var clientId = new MachineId(0xAAAA1111u);
        var clientLog = new EventIdLog();
        await using var server = new NativeQuicServer(
            serverCert, serverId, "HOST-B", new IPEndPoint(IPAddress.Loopback, 0));
        await server.StartAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var dialTask = NativeQuicClient.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint!.Port),
            clientCert, clientId, "HOST-A", logger: clientLog, ct: cts.Token);
        var acceptTask = server.AcceptedPeers.ReadAsync(cts.Token).AsTask();
        await using var clientPeer = await dialTask;
        await using var serverPeer = await acceptTask;

        for (var i = 0; i < moves; i++)
        {
            var send = clientPeer.SendAsync(
                new MouseMoveEvent { Origin = clientId, Target = MachineId.None, TimestampUnixNs = i, DeltaX = 1, DeltaY = 0 },
                cts.Token);
            send.IsCompletedSuccessfully.ShouldBeTrue();
        }

        clientPeer.SendAsync(
            new MouseButtonEvent { Origin = clientId, Target = MachineId.None, TimestampUnixNs = moves, Button = MouseButton.Left, State = ButtonState.Down },
            cts.Token).IsCompletedSuccessfully.ShouldBeTrue();

        var received = 0;
        var totalDelta = 0;
        InputEvent evt;
        while ((evt = await serverPeer.Incoming.ReadAsync(cts.Token)) is not MouseButtonEvent)
        {
            if (evt is MouseMoveEvent m)
            {
                received++;
                totalDelta += m.DeltaX;
            }
        }

        totalDelta.ShouldBe(moves);
        received.ShouldBeLessThan(moves);
        clientLog.Ids.ShouldContain(KvmLogEvents.SendQueueBackedUp.Id);
    }

    private sealed class EventIdLog : ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<int> _ids = new();

        public IReadOnlyCollection<int> Ids => _ids.ToArray();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _ids.Enqueue(eventId.Id);
    }
}
