using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;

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
/// Peers can come and go dynamically (mDNS discovery, MWB reconnects);
/// callers invoke <see cref="AttachPeer"/> and <see cref="DetachPeer"/> as
/// those events fire. Shutting the service down cancels every pump.
/// </remarks>
public sealed class BridgeService : IAsyncDisposable
{
    private readonly PacketRouter _router;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<MachineId, PeerPump> _pumps = new();
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    public BridgeService(PacketRouter router, ILogger? logger = null)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Register a freshly-established peer. Adds it to the router and
    /// starts draining its incoming channel. Throws if the same peer id
    /// is already attached.
    /// </summary>
    public void AttachPeer(IPeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ObjectDisposedException.ThrowIf(_disposed, this);

        _router.AddPeer(peer);

        var pump = new PeerPump(peer, _router, _logger);
        if (!_pumps.TryAdd(peer.Id, pump))
        {
            _router.RemovePeer(peer.Id);
            throw new InvalidOperationException($"Peer {peer.Id} is already attached.");
        }

        pump.Start(_cts.Token);
        _logger.LogInformation(
            "Bridge attached peer {Id} ({Kind}) '{Name}'", peer.Id, peer.Kind, peer.DisplayName);
    }

    /// <summary>
    /// Detach a peer. Drops its pump task and removes it from the router;
    /// does <b>not</b> dispose the underlying <see cref="IPeer"/> — the
    /// transport layer owns that lifetime.
    /// </summary>
    public async ValueTask DetachPeerAsync(MachineId id)
    {
        if (_pumps.TryRemove(id, out var pump))
        {
            await pump.StopAsync().ConfigureAwait(false);
        }

        _router.RemovePeer(id);
        _logger.LogInformation("Bridge detached peer {Id}", id);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();

        foreach (var pump in _pumps.Values)
        {
            try
            {
                await pump.StopAsync().ConfigureAwait(false);
            }
            catch
            {
                // already logged
            }
        }

        _pumps.Clear();
        _cts.Dispose();
    }

    private sealed class PeerPump
    {
        private readonly IPeer _peer;
        private readonly PacketRouter _router;
        private readonly ILogger _logger;
        private readonly CancellationTokenSource _cts = new();
        private Task? _task;

        public PeerPump(IPeer peer, PacketRouter router, ILogger logger)
        {
            _peer = peer;
            _router = router;
            _logger = logger;
        }

        public void Start(CancellationToken linkedToken)
        {
            var linked = CancellationTokenSource.CreateLinkedTokenSource(linkedToken, _cts.Token);
            _task = Task.Run(() => RunAsync(linked.Token));
        }

        private async Task RunAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var evt in _peer.Incoming.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    await _router.DispatchRemoteAsync(_peer, evt, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Graceful shutdown.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Bridge pump for peer {Id} failed", _peer.Id);
            }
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

            _cts.Dispose();
        }
    }
}
