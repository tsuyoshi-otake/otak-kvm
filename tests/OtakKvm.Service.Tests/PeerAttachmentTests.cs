using System.Net;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Service;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

namespace OtakKvm.Service.Tests;

/// <summary>
/// A session the bridge rejects is closed in both directions, and a failed
/// matrix placement never closes a session (#7). Before, an outbound
/// session stayed connected but unrouted, and an inbound one was disposed
/// when only the matrix file failed to save.
/// </summary>
public sealed class PeerAttachmentTests
{
    private const string Code = "1234567890ABCDEF";
    private static readonly MachineId PeerId = new(0x22222222u);
    private static readonly PeerPlacement Placed = new(PeerPlacementKind.PlacedEmpty, 1, 0);

    private readonly DiagnosticLogCapture<PeerAttachmentTests> _log = new();
    private readonly List<(IPeer Peer, bool DisposeOnDetach)> _attached = [];
    private readonly List<IPeer> _placed = [];

    private PeerAttachment Attachment(Exception? attachFails = null, Exception? placeFails = null) => new(
        (peer, disposeOnDetach) =>
        {
            if (attachFails is not null)
            {
                throw attachFails;
            }

            _attached.Add((peer, disposeOnDetach));
        },
        peer =>
        {
            if (placeFails is not null)
            {
                throw placeFails;
            }

            _placed.Add(peer);
            return Placed;
        },
        _log);

    [Fact]
    public void Outbound_IsAttachedWithoutBridgeOwnership_AndPlaced()
    {
        var peer = new StubPeer();

        Attachment().AttachOutbound(peer);

        _attached.ShouldBe([(peer, false)]);
        _placed.ShouldBe([peer]);
        _log.WithId(4001).ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Information);
    }

    [Fact]
    public void Outbound_RejectedByTheBridge_ThrowsBackToTheReconnector_AndIsNotPlaced()
    {
        var peer = new StubPeer();
        var rejected = new InvalidOperationException("Peer is already attached.");

        Should.Throw<InvalidOperationException>(() => Attachment(attachFails: rejected).AttachOutbound(peer))
            .ShouldBeSameAs(rejected);

        _placed.ShouldBeEmpty();
        peer.DisposeCount.ShouldBe(0, "the reconnector owns an outbound session and disposes it");
        var entry = _log.WithId(1007).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Outcome").ShouldBe(PeerAttachment.Redial);
        entry.Prop<MachineId>("PeerId").ShouldBe(PeerId);
        entry.Prop<PeerDirection>("Direction").ShouldBe(PeerDirection.Outbound);
        entry.Exception.ShouldBeSameAs(rejected);
    }

    [Fact]
    public void Outbound_PlacementFailure_KeepsTheSession()
    {
        var peer = new StubPeer();
        var ioFailure = new IOException("matrix.json is locked");

        Should.NotThrow(() => Attachment(placeFails: ioFailure).AttachOutbound(peer));

        _attached.ShouldHaveSingleItem();
        var entry = _log.WithId(4003).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Exception.ShouldBeSameAs(ioFailure);
        _log.WithId(4001).ShouldBeEmpty();
    }

    [Fact]
    public async Task Inbound_IsAttachedWithBridgeOwnership_AndPlaced()
    {
        var peer = new StubPeer(PeerDirection.Inbound);

        (await Attachment().AttachInboundAsync(peer)).ShouldBeTrue();

        _attached.ShouldBe([(peer, true)]);
        _placed.ShouldBe([peer]);
        peer.DisposeCount.ShouldBe(0);
    }

    [Fact]
    public async Task Inbound_RejectedByTheBridge_IsDisposed_AndNotPlaced()
    {
        var peer = new StubPeer(PeerDirection.Inbound);

        (await Attachment(attachFails: new InvalidOperationException("Peer is already attached."))
            .AttachInboundAsync(peer)).ShouldBeFalse();

        peer.DisposeCount.ShouldBe(1);
        _placed.ShouldBeEmpty();
        var entry = _log.WithId(1007).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Outcome").ShouldBe(PeerAttachment.Disposed);
        entry.Prop<PeerDirection>("Direction").ShouldBe(PeerDirection.Inbound);
    }

    [Fact]
    public async Task Inbound_PlacementFailure_KeepsTheSession()
    {
        var peer = new StubPeer(PeerDirection.Inbound);

        (await Attachment(placeFails: new IOException("matrix.json is locked"))
            .AttachInboundAsync(peer)).ShouldBeTrue();

        _attached.ShouldBe([(peer, true)]);
        peer.DisposeCount.ShouldBe(0);
        _log.WithId(4003).ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Warning);
        _log.WithId(1007).ShouldBeEmpty();
    }

    [Fact]
    public async Task Inbound_UnwritableMatrixFile_KeepsTheSession_AndTheSlotInMemory()
    {
        // The real store: its directory is missing, so every write fails.
        // The store logs that (4002) and keeps the slot in memory, so the
        // placement itself succeeds, a reconnect finds the slot and the next
        // placement tries the file again (#12).
        var path = Path.Combine(Path.GetTempPath(), $"otak-kvm-missing-{Guid.NewGuid():N}", "matrix.json");
        var storeLog = new DiagnosticLogCapture<MatrixStore>();
        var store = new MatrixStore(path, storeLog);
        var self = new MachineId(0x11111111u);
        var attachment = new PeerAttachment(
            (peer, disposeOnDetach) => _attached.Add((peer, disposeOnDetach)),
            peer => store.EnsurePeer(self, peer.Id, peer.DisplayName, _ => false),
            _log);
        var peer = new StubPeer(PeerDirection.Inbound);

        (await attachment.AttachInboundAsync(peer)).ShouldBeTrue();

        peer.DisposeCount.ShouldBe(0);
        _log.WithId(4003).ShouldBeEmpty();
        storeLog.WithId(4002).ShouldHaveSingleItem().Exception.ShouldBeAssignableTo<IOException>();
        store.Current.Slots.Values.ShouldContain(PeerId);

        attachment.PlaceInMatrix(peer);
        _log.WithId(4001).Select(e => e.Prop<PeerPlacementKind>("Placement"))
            .ShouldBe([PeerPlacementKind.PlacedEmpty, PeerPlacementKind.AlreadyPresent]);
        storeLog.WithId(4002).Count.ShouldBe(2, "the unchanged placement retries the write");
        File.Exists(path).ShouldBeFalse();
    }

    [Fact]
    public async Task Inbound_RejectedSessionWhoseDisposeThrows_IsLoggedAtDebug_AndDoesNotThrow()
    {
        var peer = new StubPeer(PeerDirection.Inbound) { DisposeFails = true };

        (await Attachment(attachFails: new InvalidOperationException("rejected"))
            .AttachInboundAsync(peer)).ShouldBeFalse();

        peer.DisposeCount.ShouldBe(1);
        _log.WithId(1004).ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Debug);
    }

    [Theory]
    [InlineData(PeerPlacementKind.Ignored, LogLevel.Debug)]
    [InlineData(PeerPlacementKind.AlreadyPresent, LogLevel.Debug)]
    [InlineData(PeerPlacementKind.NoRoom, LogLevel.Warning)]
    [InlineData(PeerPlacementKind.PlacedEmpty, LogLevel.Information)]
    [InlineData(PeerPlacementKind.ReplacedSameName, LogLevel.Information)]
    [InlineData(PeerPlacementKind.ReplacedStale, LogLevel.Information)]
    [InlineData(PeerPlacementKind.MovedToSameName, LogLevel.Information)]
    public void Placement_IsLoggedAtItsLevel(PeerPlacementKind kind, LogLevel level)
    {
        var attachment = new PeerAttachment((_, _) => { }, _ => new PeerPlacement(kind, 2, 1), _log);

        attachment.PlaceInMatrix(new StubPeer());

        var entry = _log.WithId(4001).ShouldHaveSingleItem();
        entry.Level.ShouldBe(level);
        entry.Prop<PeerPlacementKind>("Placement").ShouldBe(kind);
        entry.Prop<int>("SlotX").ShouldBe(2);
        entry.Prop<int>("SlotY").ShouldBe(1);
    }

    [Fact]
    public async Task Outbound_RejectedByTheBridge_IsClosedAndRedialledByTheReconnector()
    {
        // The real reconnector and server: the rejected session must end
        // (the server sees its stream close) and the loop must dial again
        // after its backoff, instead of holding a session nobody routes.
        var clock = new SystemClock();
        var serverCtx = new LegacyPeerContext(new MachineId(0xBBBB2222u), "HOST-B", Code, clock);
        var clientCtx = new LegacyPeerContext(new MachineId(0xAAAA1111u), "HOST-A", Code, clock);
        var serverLog = new DiagnosticLogCapture<LegacyTcpServer>();
        await using var server = new LegacyTcpServer(serverCtx, new IPEndPoint(IPAddress.Loopback, 0), serverLog);
        server.Start();

        var attempts = 0;
        var attachment = new PeerAttachment(
            (_, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new InvalidOperationException("Peer is already attached.");
                }
            },
            _ => Placed,
            _log);
        using var attached = new SemaphoreSlim(0);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await using var reconnector = new LegacyReconnector(
            "127.0.0.1",
            server.LocalEndPoint.Port,
            clientCtx,
            (peer, _) =>
            {
                attachment.AttachOutbound(peer);
                attached.Release();
                return Task.CompletedTask;
            });
        reconnector.Start();

        // Released by the second attach only: the loop dialled again.
        await attached.WaitAsync(cts.Token);

        // Wait until the server has finished setting up both connections:
        // 1034 handed over, or 1033 rejected during setup.
        while (serverLog.WithId(1033).Count + serverLog.WithId(1034).Count < 2)
        {
            await Task.Delay(20, cts.Token);
        }

        var handedOver = new List<LegacyPeer>();
        try
        {
            for (var i = serverLog.WithId(1034).Count; i > 0; i--)
            {
                handedOver.Add(await server.AcceptedPeers.ReadAsync(cts.Token));
            }

            var open = new List<LegacyPeer>(handedOver);
            if (open.Count == 1)
            {
                // The client closes the rejected session with the server's
                // later handshake Acks still unread, which resets the
                // connection. When the reset arrives before the server has
                // read the client's last Ack, the server loses that Ack and
                // ends the session during setup, without handing it over
                // (9 of 120 rounds in a probe on a 16-core machine).
                serverLog.WithId(1033).ShouldHaveSingleItem().Prop<string>("Reason").ShouldBe("ClosedDuringSetup");
            }
            else
            {
                // Both handed over: the one whose stream ends is the rejected
                // session, whichever order they arrived in.
                open.Count.ShouldBe(2);
                using var stopDraining = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                var drains = open.Select(p => DrainAsync(p, stopDraining.Token)).ToArray();
                var ended = await Task.WhenAny(drains);
                stopDraining.Cancel();
                (await ended).ShouldBeTrue("one session's stream must end within the deadline");
                open.RemoveAt(Array.IndexOf(drains, ended));
            }

            // The redialled session is the one the bridge kept, still open.
            open.ShouldHaveSingleItem().State.ShouldNotBe(PeerState.Lost);
        }
        finally
        {
            foreach (var peer in handedOver)
            {
                await peer.DisposeAsync();
            }
        }

        Volatile.Read(ref attempts).ShouldBe(2);
        _log.WithId(1007).ShouldHaveSingleItem().Prop<string>("Outcome").ShouldBe(PeerAttachment.Redial);
    }

    /// <summary>True when the stream ended, false when <paramref name="ct"/> stopped the wait.</summary>
    private static async Task<bool> DrainAsync(IPeer peer, CancellationToken ct)
    {
        try
        {
            await foreach (var _ in peer.Incoming.ReadAllAsync(ct))
            {
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private sealed class StubPeer(PeerDirection direction = PeerDirection.Outbound) : IPeer
    {
        private readonly Channel<InputEvent> _in = Channel.CreateUnbounded<InputEvent>();
        private int _disposeCount;

        public MachineId Id => PeerId;

        public string DisplayName => "laptop";

        public PeerKind Kind => PeerKind.Legacy;

        public PeerState State => PeerState.Connected;

        public PeerDirection Direction { get; } = direction;

        public string? RemoteEndpoint => null;

        public bool DisposeFails { get; init; }

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public event Action<IPeer, PeerState>? StateChanged
        {
            add { }
            remove { }
        }

        public ChannelReader<InputEvent> Incoming => _in.Reader;

        public ValueTask SendAsync(InputEvent evt, CancellationToken ct) => ValueTask.CompletedTask;

        public Task ReconnectAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return DisposeFails
                ? ValueTask.FromException(new IOException("socket already reset"))
                : ValueTask.CompletedTask;
        }
    }
}
