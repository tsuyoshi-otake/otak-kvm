using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Bridge;

/// <summary>
/// Glues <see cref="IPeer"/> instances to the shared
/// <see cref="PacketRouter"/>. For each registered peer the bridge runs a
/// pump task that drains the peer's <see cref="IPeer.Incoming"/> channel
/// and hands every event to
/// <see cref="PacketRouter.DispatchRemoteAsync"/>. That's the whole bridge
/// — TTL loop prevention and fan-out to sibling peers already live in the
/// router.
/// </summary>
/// <remarks>
/// <para>Peers can come and go dynamically (mDNS discovery, MWB reconnects);
/// callers invoke <see cref="AttachPeer"/> as sessions are established.
/// A peer leaves the router on exactly one of three paths, each of which
/// raises <see cref="PeerDetached"/> once:</para>
/// <list type="bullet">
/// <item>Connection loss — its <see cref="IPeer.Incoming"/> channel
///       completes (both transports complete it when the session dies).</item>
/// <item>Replacement — a newer session with the same id attaches while the
///       old one is already <see cref="PeerState.Lost"/>.</item>
/// <item>Explicit <see cref="DetachPeerAsync"/> (tests; the service relies
///       on the first two).</item>
/// </list>
/// <para>Ownership: the bridge disposes a peer only when it was attached
/// with <c>disposeOnDetach: true</c> (inbound sessions nobody else owns).
/// Outbound sessions stay owned by their reconnector.</para>
/// <para>Shutting the service down cancels every pump and disposes owned
/// peers.</para>
/// </remarks>
public sealed class BridgeService : IAsyncDisposable
{
    private readonly PacketRouter _router;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<MachineId, PeerPump> _pumps = new();
    private readonly object _membershipGate = new();
    private readonly CancellationTokenSource _cts = new();

    // Keyed by peer id: bounded by the number of distinct machines ever seen.
    private readonly LogRateLimiter<MachineId> _routeFailureGate;
    private bool _disposed;

    public BridgeService(
        PacketRouter router,
        ILogger? logger = null,
        TimeProvider? timeProvider = null)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _logger = logger ?? NullLogger.Instance;
        _routeFailureGate = new LogRateLimiter<MachineId>(PacketRouter.DefaultLogWindow, timeProvider);
    }

    /// <summary>Why a peer left the bridge; carried on the <c>PeerDetached</c> log line.</summary>
    private enum DetachReason
    {
        PumpCompleted,
        Explicit,
        Replaced,
        Shutdown,
    }

    /// <summary>
    /// Raised after a peer has been removed from the router (connection
    /// loss, replacement, or explicit detach). Invoked on a pool thread;
    /// handlers must not block.
    /// </summary>
    public event Action<IPeer>? PeerDetached;

    /// <summary>
    /// Register a freshly-established peer. Adds it to the router and
    /// starts draining its incoming channel. A previous session with the
    /// same id that is already <see cref="PeerState.Lost"/> is replaced;
    /// a live one makes this throw.
    /// </summary>
    /// <param name="disposeOnDetach">
    /// True when the bridge owns the peer's lifetime and must dispose it
    /// once it leaves the router.
    /// </param>
    public void AttachPeer(IPeer peer, bool disposeOnDetach = false)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var pump = new PeerPump(peer, disposeOnDetach, _router, _logger, _routeFailureGate, OnPumpCompleted);
        PeerPump? replaced = null;
        lock (_membershipGate)
        {
            if (_pumps.TryGetValue(peer.Id, out var existing))
            {
                if (ReferenceEquals(existing.Peer, peer) || existing.Peer.State != PeerState.Lost)
                {
                    throw new InvalidOperationException($"Peer {peer.Id} is already attached.");
                }

                _pumps.TryRemove(KeyValuePair.Create(peer.Id, existing));
                _router.RemovePeer(existing.Peer);
                replaced = existing;
            }

            _router.AddPeer(peer);
            _pumps[peer.Id] = pump;
        }

        pump.Start(_cts.Token);
        _logger.LogInformation(
            KvmLogEvents.PeerAttached,
            "Bridge attached peer {PeerId} ({Kind}) '{Name}' {Direction} {Endpoint} (bridgeOwned={DisposeOnDetach})",
            peer.Id, peer.Kind, peer.DisplayName, peer.Direction, peer.RemoteEndpoint, disposeOnDetach);

        if (replaced is not null)
        {
            _logger.LogInformation(
                KvmLogEvents.PeerDetached,
                "Bridge detached peer {PeerId} ({Reason}: a newer session attached)",
                peer.Id, DetachReason.Replaced);
            _ = FinishDetachAsync(replaced, stopPump: true);
        }
    }

    /// <summary>
    /// Detach a peer explicitly. Stops its pump, removes it from the router
    /// and raises <see cref="PeerDetached"/>; disposes it only if it was
    /// attached with <c>disposeOnDetach: true</c>.
    /// </summary>
    internal async ValueTask DetachPeerAsync(MachineId id)
    {
        PeerPump? pump;
        lock (_membershipGate)
        {
            if (_pumps.TryRemove(id, out pump))
            {
                _router.RemovePeer(pump.Peer);
            }
        }

        if (pump is null)
        {
            return;
        }

        await FinishDetachAsync(pump, stopPump: true).ConfigureAwait(false);
        _logger.LogInformation(
            KvmLogEvents.PeerDetached,
            "Bridge detached peer {PeerId} ({Reason})", id, DetachReason.Explicit);
    }

    /// <summary>
    /// Called by a pump whose peer's Incoming channel completed. Removal is
    /// instance-checked so a late completion of an old session never evicts
    /// a newer session with the same id.
    /// </summary>
    private void OnPumpCompleted(PeerPump pump)
    {
        bool removed;
        lock (_membershipGate)
        {
            removed = _pumps.TryRemove(KeyValuePair.Create(pump.Peer.Id, pump));
            if (removed)
            {
                _router.RemovePeer(pump.Peer);
            }
        }

        if (!removed)
        {
            // Already replaced or explicitly detached; that path owns the
            // detach notification.
            return;
        }

        _logger.LogInformation(
            KvmLogEvents.PeerDetached,
            "Bridge detached peer {PeerId} ({Reason}: connection lost)",
            pump.Peer.Id, DetachReason.PumpCompleted);
        _ = FinishDetachAsync(pump, stopPump: false);
    }

    private async Task FinishDetachAsync(PeerPump pump, bool stopPump)
    {
        if (stopPump)
        {
            await pump.StopAsync().ConfigureAwait(false);
        }
        else
        {
            pump.ReleaseResources();
        }

        try
        {
            PeerDetached?.Invoke(pump.Peer);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                KvmLogEvents.PeerDetachedHandlerFailed,
                ex, "PeerDetached handler failed for peer {PeerId}", pump.Peer.Id);
        }

        if (pump.DisposeOnDetach)
        {
            await DisposePeerSafeAsync(pump.Peer).ConfigureAwait(false);
        }
    }

    private async Task DisposePeerSafeAsync(IPeer peer)
    {
        try
        {
            await peer.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                KvmLogEvents.PeerDisposeFailed, ex, "Dispose of peer {PeerId} failed", peer.Id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();

        PeerPump[] pumps;
        lock (_membershipGate)
        {
            pumps = [.. _pumps.Values];
            _pumps.Clear();
            foreach (var pump in pumps)
            {
                _router.RemovePeer(pump.Peer);
            }
        }

        foreach (var pump in pumps)
        {
            _logger.LogInformation(
                KvmLogEvents.PeerDetached,
                "Bridge detached peer {PeerId} ({Reason}: bridge stopping)",
                pump.Peer.Id, DetachReason.Shutdown);
            await pump.StopAsync().ConfigureAwait(false);
            if (pump.DisposeOnDetach)
            {
                await DisposePeerSafeAsync(pump.Peer).ConfigureAwait(false);
            }
        }

        _cts.Dispose();
    }

    private sealed class PeerPump
    {
        private readonly PacketRouter _router;
        private readonly ILogger _logger;
        private readonly LogRateLimiter<MachineId> _routeFailureGate;
        private readonly Action<PeerPump> _onCompleted;
        private readonly CancellationTokenSource _cts = new();
        private CancellationTokenSource? _linked;
        private Task? _task;

        public PeerPump(
            IPeer peer,
            bool disposeOnDetach,
            PacketRouter router,
            ILogger logger,
            LogRateLimiter<MachineId> routeFailureGate,
            Action<PeerPump> onCompleted)
        {
            Peer = peer;
            DisposeOnDetach = disposeOnDetach;
            _router = router;
            _logger = logger;
            _routeFailureGate = routeFailureGate;
            _onCompleted = onCompleted;
        }

        public IPeer Peer { get; }

        public bool DisposeOnDetach { get; }

        public void Start(CancellationToken linkedToken)
        {
            _linked = CancellationTokenSource.CreateLinkedTokenSource(linkedToken, _cts.Token);
            var token = _linked.Token;
            _task = Task.Run(() => RunAsync(token));
        }

        private async Task RunAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var evt in Peer.Incoming.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    try
                    {
                        await _router.DispatchRemoteAsync(Peer, evt, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // One bad event must not silently stop the session.
                        var gate = _routeFailureGate.Check(Peer.Id);
                        if (gate.Emit)
                        {
                            _logger.LogWarning(
                                KvmLogEvents.RouteFailed,
                                ex,
                                "Bridge failed to route {Type} from peer {PeerId} ({Suppressed} similar failure(s) suppressed since last report)",
                                evt.GetType().Name, Peer.Id, gate.Suppressed);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Stopped by the bridge (detach / replacement / shutdown).
                return;
            }
            catch (Exception ex)
            {
                // Channel completed with an error — same as a lost session.
                _logger.LogDebug(
                    KvmLogEvents.PumpEndedWithError, ex, "Bridge pump for peer {PeerId} ended with error", Peer.Id);
            }

            _onCompleted(this);
        }

        public async Task StopAsync()
        {
            if (!_cts.IsCancellationRequested)
            {
                _cts.Cancel();
            }

            if (_task is not null)
            {
                try
                {
                    await _task.ConfigureAwait(false);
                }
                catch
                {
                    // already logged
                }
            }

            ReleaseResources();
        }

        public void ReleaseResources()
        {
            _linked?.Dispose();
            _cts.Dispose();
        }
    }
}
