using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using OtakKvm.Bridge;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Bridge.Tests;

/// <summary>
/// What the bridge writes to the diagnostics log when sessions come and go:
/// attach (with endpoint and direction), detach (with the reason) and the two failure paths.
/// </summary>
public class BridgeDiagnosticsTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Attach_LogsPeerEndpointDirectionAndOwnership()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router, log);
        var peer = new SessionPeer(new MachineId(0xB1u), "PC-B", PeerKind.Legacy, PeerDirection.Outbound, "10.0.0.2:15101");

        bridge.AttachPeer(peer, disposeOnDetach: true);

        var attached = log.WithId(KvmLogEvents.PeerAttached.Id).ShouldHaveSingleItem();
        attached.Level.ShouldBe(LogLevel.Information);
        attached.Prop<MachineId>("PeerId").ShouldBe(new MachineId(0xB1u));
        attached.Prop<string>("Name").ShouldBe("PC-B");
        attached.Prop<PeerKind>("Kind").ShouldBe(PeerKind.Legacy);
        attached.Prop<PeerDirection>("Direction").ShouldBe(PeerDirection.Outbound);
        attached.Prop<string>("Endpoint").ShouldBe("10.0.0.2:15101");
        attached.Prop<bool>("DisposeOnDetach").ShouldBeTrue();
    }

    [Fact]
    public async Task Attach_OfPeerWithoutEndpoint_LogsUnknownDirectionAndNoEndpoint()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router, log);

        bridge.AttachPeer(new SessionPeer(new MachineId(0xB2u), "PC-C", PeerKind.Native));

        var attached = log.WithId(KvmLogEvents.PeerAttached.Id).ShouldHaveSingleItem();
        attached.Prop<PeerDirection>("Direction").ShouldBe(PeerDirection.Unknown);
        attached.Properties["Endpoint"].ShouldBeNull();
    }

    [Fact]
    public async Task ExplicitDetach_LogsReasonExplicit()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router, log);
        bridge.AttachPeer(new SessionPeer(new MachineId(0xB3u), "PC-D", PeerKind.Native));

        await bridge.DetachPeerAsync(new MachineId(0xB3u));

        DetachReasons(log, 0xB3u).ShouldHaveSingleItem().ShouldBe("Explicit");
    }

    [Fact]
    public async Task LostConnection_LogsReasonPumpCompleted()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router, log);
        var peer = new SessionPeer(new MachineId(0xB4u), "PC-E", PeerKind.Legacy);
        bridge.AttachPeer(peer);

        peer.EndSession();

        await WaitUntilAsync(() => DetachReasons(log, 0xB4u).Count == 1);
        DetachReasons(log, 0xB4u).ShouldHaveSingleItem().ShouldBe("PumpCompleted");
    }

    [Fact]
    public async Task NewSessionWithSameId_LogsOldOneAsReplaced()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router, log);
        var first = new SessionPeer(new MachineId(0xB5u), "PC-F", PeerKind.Legacy);
        bridge.AttachPeer(first);
        first.MarkLost();

        bridge.AttachPeer(new SessionPeer(new MachineId(0xB5u), "PC-F", PeerKind.Legacy));

        log.WithId(KvmLogEvents.PeerAttached.Id).Count.ShouldBe(2);
        DetachReasons(log, 0xB5u).ShouldHaveSingleItem().ShouldBe("Replaced");
    }

    [Fact]
    public async Task BridgeShutdown_LogsReasonShutdownForEachLivePeer()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        var bridge = new BridgeService(router, log);
        bridge.AttachPeer(new SessionPeer(new MachineId(0xB6u), "PC-G", PeerKind.Native));
        bridge.AttachPeer(new SessionPeer(new MachineId(0xB7u), "PC-H", PeerKind.Legacy));

        await bridge.DisposeAsync();

        DetachReasons(log, 0xB6u).ShouldHaveSingleItem().ShouldBe("Shutdown");
        DetachReasons(log, 0xB7u).ShouldHaveSingleItem().ShouldBe("Shutdown");
    }

    [Fact]
    public async Task ThrowingDetachedHandler_IsLoggedAsWarningWithTheException()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router, log);
        bridge.PeerDetached += _ => throw new InvalidOperationException("handler broke");
        bridge.AttachPeer(new SessionPeer(new MachineId(0xB8u), "PC-I", PeerKind.Native));

        await bridge.DetachPeerAsync(new MachineId(0xB8u));

        var failure = log.WithId(KvmLogEvents.PeerDetachedHandlerFailed.Id).ShouldHaveSingleItem();
        failure.Level.ShouldBe(LogLevel.Warning);
        failure.Prop<MachineId>("PeerId").ShouldBe(new MachineId(0xB8u));
        failure.Exception.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("handler broke");
    }

    [Fact]
    public async Task FailingDisposeOfBridgeOwnedPeer_IsLoggedAtDebugWithTheException()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router, log);
        bridge.AttachPeer(new SessionPeer(new MachineId(0xB9u), "PC-J", PeerKind.Native) { DisposeThrows = true }, disposeOnDetach: true);

        await bridge.DetachPeerAsync(new MachineId(0xB9u));

        var failure = log.WithId(KvmLogEvents.PeerDisposeFailed.Id).ShouldHaveSingleItem();
        failure.Level.ShouldBe(LogLevel.Debug);
        failure.Prop<MachineId>("PeerId").ShouldBe(new MachineId(0xB9u));
        failure.Exception.ShouldBeOfType<IOException>();
    }

    [Fact]
    public async Task IncomingChannelFailing_IsLoggedAtDebugAndEndsTheSession()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router, log);
        var peer = new SessionPeer(new MachineId(0xBAu), "PC-K", PeerKind.Legacy);
        bridge.AttachPeer(peer);

        peer.EndSession(new IOException("socket reset"));

        await WaitUntilAsync(() => DetachReasons(log, 0xBAu).Count == 1);
        var ended = log.WithId(KvmLogEvents.PumpEndedWithError.Id).ShouldHaveSingleItem();
        ended.Level.ShouldBe(LogLevel.Debug);
        ended.Prop<MachineId>("PeerId").ShouldBe(new MachineId(0xBAu));
        ended.Exception.ShouldBeOfType<IOException>().Message.ShouldBe("socket reset");
        DetachReasons(log, 0xBAu).ShouldHaveSingleItem().ShouldBe("PumpCompleted");
    }

    [Fact]
    public async Task SecondLiveSession_IsLoggedAsStandby_WithItsEndpointAndDirection()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router, log);
        bridge.AttachPeer(new SessionPeer(new MachineId(0xC1u), "PC-L", PeerKind.Legacy, PeerDirection.Outbound, "10.0.0.3:15101"));

        bridge.AttachPeer(
            new SessionPeer(new MachineId(0xC1u), "PC-L", PeerKind.Legacy, PeerDirection.Inbound, "10.0.0.3:50123"),
            disposeOnDetach: true);

        log.WithId(KvmLogEvents.PeerAttached.Id).ShouldHaveSingleItem();
        var standby = log.WithId(KvmLogEvents.PeerStandby.Id).ShouldHaveSingleItem();
        standby.Level.ShouldBe(LogLevel.Information);
        standby.Prop<MachineId>("PeerId").ShouldBe(new MachineId(0xC1u));
        standby.Prop<string>("Name").ShouldBe("PC-L");
        standby.Prop<PeerKind>("Kind").ShouldBe(PeerKind.Legacy);
        standby.Prop<PeerDirection>("Direction").ShouldBe(PeerDirection.Inbound);
        standby.Prop<string>("Endpoint").ShouldBe("10.0.0.3:50123");
        standby.Prop<bool>("DisposeOnDetach").ShouldBeTrue();
        DetachReasons(log, 0xC1u).ShouldBeEmpty();
    }

    [Fact]
    public async Task PrimaryLoss_IsLoggedAsPumpCompleted_ThenThePromotion()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router, log);
        var primary = new SessionPeer(new MachineId(0xC2u), "PC-M", PeerKind.Legacy, PeerDirection.Outbound, "10.0.0.4:15101");
        bridge.AttachPeer(primary);
        bridge.AttachPeer(new SessionPeer(new MachineId(0xC2u), "PC-M", PeerKind.Legacy, PeerDirection.Inbound, "10.0.0.4:50124"));

        primary.EndSession();

        await WaitUntilAsync(() => log.WithId(KvmLogEvents.PeerPromoted.Id).Count == 1);
        DetachReasons(log, 0xC2u).ShouldHaveSingleItem().ShouldBe("PumpCompleted");
        var promoted = log.WithId(KvmLogEvents.PeerPromoted.Id).ShouldHaveSingleItem();
        promoted.Level.ShouldBe(LogLevel.Information);
        promoted.Prop<MachineId>("PeerId").ShouldBe(new MachineId(0xC2u));
        promoted.Prop<PeerDirection>("Direction").ShouldBe(PeerDirection.Inbound);
        promoted.Prop<string>("Endpoint").ShouldBe("10.0.0.4:50124");
        promoted.Prop<object>("Reason").ToString().ShouldBe("PumpCompleted");
    }

    [Fact]
    public async Task ALostPrimaryReplacedWhileAStandbyIsLive_IsLoggedAsReplaced_ThenThePromotion()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router, log);
        var primary = new SessionPeer(new MachineId(0xC3u), "PC-N", PeerKind.Legacy);
        bridge.AttachPeer(primary);
        bridge.AttachPeer(new SessionPeer(new MachineId(0xC3u), "PC-N", PeerKind.Legacy));
        primary.MarkLost();

        bridge.AttachPeer(new SessionPeer(new MachineId(0xC3u), "PC-N", PeerKind.Legacy));

        DetachReasons(log, 0xC3u).ShouldHaveSingleItem().ShouldBe("Replaced");
        log.WithId(KvmLogEvents.PeerPromoted.Id).ShouldHaveSingleItem()
            .Prop<object>("Reason").ToString().ShouldBe("Replaced");
        log.WithId(KvmLogEvents.PeerAttached.Id).ShouldHaveSingleItem();
        log.WithId(KvmLogEvents.PeerStandby.Id).Count.ShouldBe(2);
    }

    [Fact]
    public async Task StandbyLoss_IsLoggedAsStandbyLost()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router, log);
        bridge.AttachPeer(new SessionPeer(new MachineId(0xC4u), "PC-O", PeerKind.Legacy));
        var standby = new SessionPeer(new MachineId(0xC4u), "PC-O", PeerKind.Legacy);
        bridge.AttachPeer(standby);

        standby.EndSession();

        await WaitUntilAsync(() => DetachReasons(log, 0xC4u).Count == 1);
        DetachReasons(log, 0xC4u).ShouldHaveSingleItem().ShouldBe("StandbyLost");
        log.WithId(KvmLogEvents.PeerPromoted.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task ALostStandbyReplaced_IsLoggedAsStandbyReplaced()
    {
        var log = new DiagnosticLogCapture<BridgeService>();
        using var router = new PacketRouter();
        await using var bridge = new BridgeService(router, log);
        bridge.AttachPeer(new SessionPeer(new MachineId(0xC5u), "PC-P", PeerKind.Legacy));
        var standby = new SessionPeer(new MachineId(0xC5u), "PC-P", PeerKind.Legacy);
        bridge.AttachPeer(standby);
        standby.MarkLost();

        bridge.AttachPeer(new SessionPeer(new MachineId(0xC5u), "PC-P", PeerKind.Legacy));

        DetachReasons(log, 0xC5u).ShouldHaveSingleItem().ShouldBe("StandbyReplaced");
        log.WithId(KvmLogEvents.PeerStandby.Id).Count.ShouldBe(2);
    }

    private static List<string> DetachReasons(DiagnosticLogCapture<BridgeService> log, uint peerId) =>
        [.. log.WithId(KvmLogEvents.PeerDetached.Id)
            .Where(e => e.Prop<MachineId>("PeerId") == new MachineId(peerId))
            .Select(e => e.Prop<object>("Reason").ToString()!)];

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(Patience);
        while (!condition())
        {
            await Task.Delay(10, cts.Token);
        }
    }

    /// <summary>Peer whose connection state the test drives.</summary>
    private sealed class SessionPeer(
        MachineId id,
        string name,
        PeerKind kind,
        PeerDirection direction = PeerDirection.Unknown,
        string? endpoint = null) : IPeer
    {
        private readonly Channel<InputEvent> _incoming = Channel.CreateUnbounded<InputEvent>();

        public MachineId Id { get; } = id;

        public string DisplayName { get; } = name;

        public PeerKind Kind { get; } = kind;

        public PeerState State { get; private set; } = PeerState.Connected;

        public PeerDirection Direction { get; } = direction;

        public string? RemoteEndpoint { get; } = endpoint;

        public bool DisposeThrows { get; init; }

        public event Action<IPeer, PeerState>? StateChanged
        {
            add { }
            remove { }
        }

        public ChannelReader<InputEvent> Incoming => _incoming.Reader;

        public void MarkLost() => State = PeerState.Lost;

        public void EndSession(Exception? error = null) => _incoming.Writer.TryComplete(error);

        public ValueTask SendAsync(InputEvent evt, CancellationToken ct) => ValueTask.CompletedTask;

        public Task ReconnectAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() =>
            DisposeThrows ? throw new IOException("dispose failed") : ValueTask.CompletedTask;
    }
}
