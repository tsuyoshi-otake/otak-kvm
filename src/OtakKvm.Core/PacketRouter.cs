using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace OtakKvm.Core;

/// <summary>
/// Central fan-out for <see cref="InputEvent"/>s. Services register peers with
/// the router; the router delivers events to the right peer(s) based on
/// <see cref="InputEvent.Target"/> and suppresses loops via a TTL origin
/// cache. Bridging between native and legacy peers is the primary reason this
/// lives in Core rather than in a transport.
/// </summary>
public sealed class PacketRouter : IDisposable
{
    private readonly ConcurrentDictionary<MachineId, IPeer> _peers = new();
    private readonly OriginCache _seen;
    private readonly ILogger<PacketRouter> _logger;
    private bool _disposed;

    public PacketRouter(ILogger<PacketRouter>? logger = null, TimeSpan? loopWindow = null)
    {
        _logger = logger ?? NullLogger<PacketRouter>.Instance;
        _seen = new OriginCache(loopWindow ?? TimeSpan.FromSeconds(2));
    }

    public MachineId SelfId { get; set; } = MachineId.None;

    public IReadOnlyCollection<IPeer> Peers => _peers.Values.ToArray();

    public void AddPeer(IPeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        if (!_peers.TryAdd(peer.Id, peer))
        {
            throw new InvalidOperationException($"Peer {peer.Id} is already registered.");
        }

        _logger.LogInformation("Peer registered: {PeerId} ({Kind})", peer.Id, peer.Kind);
    }

    public bool RemovePeer(MachineId id) => _peers.TryRemove(id, out _);

    /// <summary>
    /// Route an event originating locally (from the input hook) to every
    /// relevant peer.
    /// </summary>
    public async ValueTask DispatchLocalAsync(InputEvent evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (_seen.ShouldDrop(evt))
        {
            _logger.LogDebug("Dropping duplicate local event {Type} origin={Origin}", evt.GetType().Name, evt.Origin);
            return;
        }

        if (evt.Target == MachineId.None)
        {
            foreach (var peer in _peers.Values)
            {
                await SendSafeAsync(peer, evt, ct).ConfigureAwait(false);
            }
        }
        else if (_peers.TryGetValue(evt.Target, out var peer))
        {
            await SendSafeAsync(peer, evt, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Route an event that arrived from a remote peer. If we are a bridge,
    /// forward it to the other peers (except the one it arrived from). The
    /// origin cache prevents A→B→A ping-pong.
    /// </summary>
    public async ValueTask DispatchRemoteAsync(IPeer source, InputEvent evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(evt);
        if (_seen.ShouldDrop(evt))
        {
            return;
        }

        if (evt.Target != MachineId.None && evt.Target != SelfId)
        {
            if (_peers.TryGetValue(evt.Target, out var direct) && direct.Id != source.Id)
            {
                await SendSafeAsync(direct, evt, ct).ConfigureAwait(false);
            }

            return;
        }

        if (evt.Target == MachineId.None)
        {
            foreach (var peer in _peers.Values)
            {
                if (peer.Id == source.Id)
                {
                    continue;
                }

                await SendSafeAsync(peer, evt, ct).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask SendSafeAsync(IPeer peer, InputEvent evt, CancellationToken ct)
    {
        try
        {
            await peer.SendAsync(evt, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Send to {PeerId} failed; peer will reconnect", peer.Id);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _seen.Dispose();
    }

    private sealed class OriginCache : IDisposable
    {
        private readonly ConcurrentDictionary<(MachineId Origin, long Ts), byte> _entries = new();
        private readonly TimeSpan _window;
        private readonly Timer _sweeper;

        public OriginCache(TimeSpan window)
        {
            _window = window;
            _sweeper = new Timer(_ => Sweep(), null, window, window);
        }

        public bool ShouldDrop(InputEvent evt)
        {
            var key = (evt.Origin, evt.TimestampUnixNs);
            return !_entries.TryAdd(key, 0);
        }

        private void Sweep()
        {
            var cutoff = DateTimeOffset.UtcNow.Subtract(_window).ToUnixTimeMilliseconds() * 1_000_000;
            foreach (var (key, _) in _entries)
            {
                if (key.Ts < cutoff)
                {
                    _entries.TryRemove(key, out _);
                }
            }
        }

        public void Dispose() => _sweeper.Dispose();
    }
}
