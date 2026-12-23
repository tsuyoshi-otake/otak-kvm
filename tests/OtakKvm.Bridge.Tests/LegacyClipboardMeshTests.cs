using System.Collections.Concurrent;
using System.Net;
using OtakKvm.Bridge;
using OtakKvm.Core;
using OtakKvm.TestSupport;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Bridge.Tests;

/// <summary>
/// Three otak-kvm machines, each connected to both others with the MWB
/// protocol. Every one forwards what it receives, and the protocol replaces
/// the origin of clipboard content on each hop, so only the content itself
/// tells a machine that it has seen it before.
/// </summary>
public sealed class LegacyClipboardMeshTests
{
    private const string Code = "1234567890ABCDEF";

    private sealed class Node : IAsyncDisposable
    {
        private readonly PacketRouter _router;
        private readonly BridgeService _bridge;
        private readonly LegacyPeerContext _context;
        private readonly LegacyTcpServer _server;

        public Node(uint id)
        {
            var self = new MachineId(id);
            _router = new PacketRouter
            {
                SelfId = self,
                DeliverLocal = (_, evt) =>
                {
                    if (evt is ClipboardTextEvent or ClipboardImageEvent)
                    {
                        Received.Enqueue(evt);
                    }
                },
            };
            _bridge = new BridgeService(_router);
            _context = new LegacyPeerContext(self, $"NODE-{id:X}", Code, new SystemClock());
            _server = new LegacyTcpServer(_context, new IPEndPoint(IPAddress.Loopback, 0));
            _server.Start();
        }

        public ConcurrentQueue<InputEvent> Received { get; } = new();

        public async Task ConnectToAsync(Node other, CancellationToken ct)
        {
            var accepted = other._server.AcceptedPeers.ReadAsync(ct).AsTask();
            _bridge.AttachPeer(await LegacyPeer.ConnectAsync(
                "127.0.0.1", other._server.LocalEndPoint.Port, _context, ct: ct));
            other._bridge.AttachPeer(await accepted);
        }

        public ValueTask CopyAsync(InputEvent content, CancellationToken ct) =>
            _router.DispatchLocalAsync(content with { Origin = _router.SelfId }, ct);

        public async ValueTask DisposeAsync()
        {
            await _bridge.DisposeAsync();
            await _server.DisposeAsync();
            _router.Dispose();
        }
    }

    public static TheoryData<bool> Kinds => new() { true, false };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task CopiedContent_ReachesEveryMachineOnce_AndStopsThere(bool image)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var a = new Node(0xA);
        await using var b = new Node(0xB);
        await using var c = new Node(0xC);
        await a.ConnectToAsync(b, cts.Token);
        await a.ConnectToAsync(c, cts.Token);
        await b.ConnectToAsync(c, cts.Token);
        InputEvent content = image
            ? PngSample.Event(MachineId.None, PngSample.OfLength())
            : new ClipboardTextEvent { Origin = MachineId.None, Target = MachineId.None, TimestampUnixNs = 1, Text = "copied" };

        await a.CopyAsync(content, cts.Token);
        while (b.Received.IsEmpty || c.Received.IsEmpty)
        {
            await Task.Delay(10, cts.Token);
        }

        // Long enough for many rounds between three local machines.
        await Task.Delay(500, cts.Token);
        (a.Received.Count, b.Received.Count, c.Received.Count).ShouldBe((0, 1, 1));
    }
}
