using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Core;

/// <summary>
/// Central fan-out for <see cref="InputEvent"/>s. Services register peers with
/// the router; the router delivers events to the right peer(s) based on
/// <see cref="InputEvent.Target"/> and suppresses loops via a TTL origin
/// cache. Bridging between native and legacy peers is the primary reason this
/// lives in Core rather than in a transport.
/// </summary>
/// <remarks>
/// The router never waits for a peer: <see cref="IPeer.SendAsync"/> is
/// expected to queue and return at once. A send that has not completed
/// marks that peer stalled; it gets no further events until the send
/// completes (2013 / 2014), so one stuck peer never delays input to the
/// others (#20). The dispatch methods therefore always return a completed
/// <see cref="ValueTask"/> (canceled when the token was).
///
/// Diagnostics: the router never logs per event at Information or Debug.
/// Drops and failures are counted (<see cref="GetCounters"/>) and logged
/// through per-key <see cref="LogRateLimiter{TKey}"/>s; call
/// <see cref="FlushSuppressedLogs"/> periodically (the health reporter does)
/// so a count is reported even when the problem stops.
/// </remarks>
public sealed class PacketRouter : IDisposable
{
    /// <summary>Default reporting window of the per-key log rate limiters.</summary>
    public static readonly TimeSpan DefaultLogWindow = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<MachineId, IPeer> _peers = new();

    // Peers with a send that has not completed, keyed by instance; the
    // task observing that send removes the entry.
    private readonly ConcurrentDictionary<IPeer, SendStall> _stalls = new(ReferenceEqualityComparer.Instance);
    private readonly OriginCache _seen;
    private readonly ClipboardLoopGuard _clipboardLoop;
    private readonly ILogger<PacketRouter> _logger;
    private readonly LogRateLimiter<MachineId> _sendFailureGate;
    private readonly LogRateLimiter<MachineId> _deliveryFailureGate;
    private readonly LogRateLimiter<RoutingDropReason> _dropGate;
    private bool _disposed;

    private long _routedIn;
    private long _routedLocal;
    private long _routedOut;
    private long _echoDropped;
    private long _unknownTargetDropped;
    private long _deliveredLocal;
    private long _deliveryFailures;
    private long _sendFailures;
    private long _stalledSkipped;
    private long _localSequence;
    private readonly TimeProvider _time;

    public PacketRouter(
        ILogger<PacketRouter>? logger = null,
        TimeSpan? loopWindow = null,
        TimeSpan? logWindow = null,
        TimeProvider? timeProvider = null)
    {
        _logger = logger ?? NullLogger<PacketRouter>.Instance;
        _time = timeProvider ?? TimeProvider.System;
        _seen = new OriginCache(loopWindow ?? TimeSpan.FromSeconds(2));
        _clipboardLoop = new ClipboardLoopGuard(_time);
        var window = logWindow ?? DefaultLogWindow;
        _sendFailureGate = new LogRateLimiter<MachineId>(window, timeProvider);
        _deliveryFailureGate = new LogRateLimiter<MachineId>(window, timeProvider);
        _dropGate = new LogRateLimiter<RoutingDropReason>(window, timeProvider);
    }

    public MachineId SelfId { get; set; } = MachineId.None;

    /// <summary>
    /// Sink for remote events addressed to this host: <see cref="InputEvent.Target"/>
    /// equal to <see cref="SelfId"/>, or a broadcast (<see cref="MachineId.None"/>,
    /// MWB <c>Des = ALL</c>). Invoked on the source peer's pump thread after
    /// any bridge forwarding; exceptions are logged and swallowed. Null =
    /// remote input is not applied locally.
    /// </summary>
    public Action<IPeer, InputEvent>? DeliverLocal { get; set; }

    public IReadOnlyCollection<IPeer> Peers => _peers.Values.ToArray();

    /// <summary>Copy of the monotonic routing counters (see <see cref="RouterCounters"/>).</summary>
    public RouterCounters GetCounters() => new(
        Interlocked.Read(ref _routedIn),
        Interlocked.Read(ref _routedLocal),
        Interlocked.Read(ref _routedOut),
        Interlocked.Read(ref _echoDropped),
        Interlocked.Read(ref _unknownTargetDropped),
        Interlocked.Read(ref _deliveredLocal),
        Interlocked.Read(ref _deliveryFailures),
        Interlocked.Read(ref _sendFailures),
        Interlocked.Read(ref _stalledSkipped));

    public void AddPeer(IPeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        if (!_peers.TryAdd(peer.Id, peer))
        {
            throw new InvalidOperationException($"Peer {peer.Id} is already registered.");
        }

        _logger.LogInformation(
            KvmLogEvents.PeerRegistered, "Peer registered: {PeerId} ({Kind})", peer.Id, peer.Kind);
    }

    public bool RemovePeer(MachineId id)
    {
        var removed = _peers.TryRemove(id, out _);
        if (removed)
        {
            ReportAndForgetPeerGates(id);
        }

        return removed;
    }

    /// <summary>
    /// Remove <paramref name="peer"/> only if it is still the instance
    /// registered under its id — a stale session must never evict a newer
    /// session that reconnected with the same id.
    /// </summary>
    public bool RemovePeer(IPeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        var removed = _peers.TryRemove(KeyValuePair.Create(peer.Id, peer));
        if (removed)
        {
            ReportAndForgetPeerGates(peer.Id);
        }

        return removed;
    }

    /// <summary>
    /// Register <paramref name="replacement"/> in place of
    /// <paramref name="current"/> in one step, so <see cref="HasPeer"/> never
    /// reports the id as gone in between (the bridge promoting a standby
    /// session, #46). The peer's rate-limited log state is kept: it is the
    /// same machine.
    /// </summary>
    /// <returns>False, and nothing changes, when <paramref name="current"/>
    /// is not the instance registered under its id.</returns>
    /// <exception cref="ArgumentException">The two peers have different ids.</exception>
    public bool ReplacePeer(IPeer current, IPeer replacement)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(replacement);
        if (current.Id != replacement.Id)
        {
            throw new ArgumentException(
                $"Peer {replacement.Id} cannot replace peer {current.Id}.", nameof(replacement));
        }

        if (!_peers.TryUpdate(current.Id, replacement, current))
        {
            return false;
        }

        _logger.LogInformation(
            KvmLogEvents.PeerRegistered, "Peer registered: {PeerId} ({Kind})", replacement.Id, replacement.Kind);
        return true;
    }

    /// <summary>True while a session for <paramref name="id"/> is registered.</summary>
    public bool HasPeer(MachineId id) => _peers.ContainsKey(id);

    /// <summary>Whether any peer has a live session.</summary>
    public bool HasPeers => !_peers.IsEmpty;

    /// <summary>
    /// Route an event originating locally (from the input hook) to every
    /// relevant peer. A local event is never an echo, so it is not checked
    /// against the loop guard; it is numbered (<see cref="InputEvent.Sequence"/>)
    /// when the caller left it at 0, so peers can tell apart two events from
    /// the same millisecond.
    /// </summary>
    public ValueTask DispatchLocalAsync(InputEvent evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (ct.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(ct);
        }

        if (evt.Sequence == 0)
        {
            evt = evt with { Sequence = Interlocked.Increment(ref _localSequence) };
        }

        // Never held back: the user copied it here.
        _clipboardLoop.Record(SelfId, evt);
        Interlocked.Increment(ref _routedLocal);
        if (evt.Target == MachineId.None)
        {
            foreach (var peer in _peers.Values)
            {
                Send(peer, evt, ct);
            }
        }
        else if (_peers.TryGetValue(evt.Target, out var peer))
        {
            Send(peer, evt, ct);
        }
        else
        {
            RecordDrop(RoutingDropReason.UnknownTarget, evt);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Route an event that arrived from a remote peer. If we are a bridge,
    /// forward it to the other peers (except the one it arrived from). Our
    /// own events coming back are dropped by origin; the origin cache, keyed
    /// on (origin, timestamp, sequence), drops an event that reaches us a
    /// second time through another bridge (A→B→A ping-pong). Clipboard content
    /// loses all three on an MWB hop, so while more than one peer is
    /// connected it is also recognised by its content
    /// (<see cref="ClipboardLoopGuard"/>).
    /// </summary>
    public ValueTask DispatchRemoteAsync(IPeer source, InputEvent evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(evt);
        if (ct.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(ct);
        }

        if ((SelfId != MachineId.None && evt.Origin == SelfId) || _seen.ShouldDrop(evt))
        {
            RecordDrop(RoutingDropReason.EchoGuard, evt);
            return ValueTask.CompletedTask;
        }

        // With a single peer nothing can go around, and content that comes
        // back from it was copied there again.
        if (!_clipboardLoop.Record(source.Id, evt) && _peers.Count > 1)
        {
            RecordDrop(RoutingDropReason.EchoGuard, evt);
            return ValueTask.CompletedTask;
        }

        Interlocked.Increment(ref _routedIn);
        if (evt.Target != MachineId.None && evt.Target != SelfId)
        {
            if (!_peers.TryGetValue(evt.Target, out var direct))
            {
                RecordDrop(RoutingDropReason.UnknownTarget, evt);
            }
            else if (direct.Id == source.Id)
            {
                RecordDrop(RoutingDropReason.EchoGuard, evt);
            }
            else
            {
                Send(direct, evt, ct);
            }

            return ValueTask.CompletedTask;
        }

        if (evt.Target == MachineId.None)
        {
            foreach (var peer in _peers.Values)
            {
                if (peer.Id == source.Id)
                {
                    continue;
                }

                Send(peer, evt, ct);
            }
        }

        // Addressed to us (or to everyone): apply locally.
        var sink = DeliverLocal;
        if (sink is not null)
        {
            try
            {
                sink(source, evt);
                Interlocked.Increment(ref _deliveredLocal);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _deliveryFailures);
                var gate = _deliveryFailureGate.Check(source.Id);
                if (gate.Emit)
                {
                    _logger.LogWarning(
                        KvmLogEvents.LocalDeliveryFailed,
                        ex,
                        "Local delivery of {Type} from {PeerId} failed ({Suppressed} similar failure(s) suppressed since last report)",
                        evt.GetType().Name, source.Id, gate.Suppressed);
                }
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Report the occurrences the rate limiters swallowed (send failures and
    /// routing drops). With <paramref name="force"/> false only keys whose
    /// window has elapsed are reported, so calling this on a timer keeps the
    /// "at most once per window" guarantee; <see cref="Dispose"/> forces.
    /// </summary>
    public void FlushSuppressedLogs(bool force = false)
    {
        _sendFailureGate.Drain(
            r => LogSendFailuresSuppressed(r.Key, r.Suppressed), force);
        _dropGate.Drain(
            r => _logger.LogDebug(
                KvmLogEvents.RoutingDropsSuppressed,
                "{Suppressed} routing drop(s) ({Reason}) not reported in the last {WindowSeconds}s",
                r.Suppressed, r.Key, _dropGate.Window.TotalSeconds),
            force);
    }

    /// <summary>
    /// Hands <paramref name="evt"/> to <paramref name="peer"/> without waiting
    /// for it. A send that does not complete at once marks the peer stalled
    /// until it does; meanwhile the peer is skipped rather than given more
    /// sends to wait on.
    /// </summary>
    private void Send(IPeer peer, InputEvent evt, CancellationToken ct)
    {
        if (_stalls.TryGetValue(peer, out var stalled))
        {
            Interlocked.Increment(ref stalled.Skipped);
            Interlocked.Increment(ref _stalledSkipped);
            return;
        }

        ValueTask send;
        try
        {
            send = peer.SendAsync(evt, ct);
        }
        catch (Exception ex)
        {
            RecordSendFailure(peer, evt, ex);
            return;
        }

        if (!send.IsCompleted)
        {
            var stall = new SendStall(_time.GetTimestamp());
            var owns = _stalls.TryAdd(peer, stall);
            if (owns)
            {
                _logger.LogWarning(
                    KvmLogEvents.PeerSendStalled,
                    "Send of {Type} to {PeerId} ({Kind}) did not complete; skipping this peer until it does so the others are not delayed",
                    evt.GetType().Name, peer.Id, peer.Kind);
            }

            _ = ObserveStalledSendAsync(peer, evt, send, owns ? stall : null);
            return;
        }

        try
        {
            send.GetAwaiter().GetResult();
            Interlocked.Increment(ref _routedOut);
        }
        catch (Exception ex)
        {
            RecordSendFailure(peer, evt, ex);
        }
    }

    // Owns the stall it was given: ends it once the send completes and
    // reports how long it lasted and how many events the peer missed.
    private async Task ObserveStalledSendAsync(IPeer peer, InputEvent evt, ValueTask send, SendStall? stall)
    {
        try
        {
            await send.ConfigureAwait(false);
            Interlocked.Increment(ref _routedOut);
        }
        catch (Exception ex)
        {
            RecordSendFailure(peer, evt, ex);
        }
        finally
        {
            if (stall is not null && _stalls.TryRemove(KeyValuePair.Create(peer, stall)))
            {
                _logger.LogInformation(
                    KvmLogEvents.PeerSendResumed,
                    "Send to {PeerId} ({Kind}) completed after {StalledMs} ms; {Skipped} event(s) were not sent to it meanwhile",
                    peer.Id,
                    peer.Kind,
                    (long)_time.GetElapsedTime(stall.StartedAt).TotalMilliseconds,
                    Interlocked.Read(ref stall.Skipped));
            }
        }
    }

    // A canceled send means the service is stopping; it is not a failure.
    private void RecordSendFailure(IPeer peer, InputEvent evt, Exception ex)
    {
        if (ex is OperationCanceledException)
        {
            return;
        }

        Interlocked.Increment(ref _sendFailures);
        var gate = _sendFailureGate.Check(peer.Id);
        if (gate.Emit)
        {
            _logger.LogWarning(
                KvmLogEvents.SendFailed,
                ex,
                "Send to {PeerId} failed; peer will reconnect (type {Type}, {Suppressed} similar failure(s) suppressed since last report)",
                peer.Id, evt.GetType().Name, gate.Suppressed);
        }
    }

    private void RecordDrop(RoutingDropReason reason, InputEvent evt)
    {
        if (reason == RoutingDropReason.EchoGuard)
        {
            Interlocked.Increment(ref _echoDropped);
        }
        else
        {
            Interlocked.Increment(ref _unknownTargetDropped);
        }

        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace(
                KvmLogEvents.RoutingDropTrace,
                "Routing drop {Reason}: {Type} origin={Origin} target={Target}",
                reason, evt.GetType().Name, evt.Origin, evt.Target);
        }

        var gate = _dropGate.Check(reason);
        if (gate.Emit)
        {
            _logger.LogDebug(
                KvmLogEvents.RoutingDrop,
                "Routing drop {Reason}: {Type} origin={Origin} target={Target} ({Suppressed} more since last report)",
                reason, evt.GetType().Name, evt.Origin, evt.Target, gate.Suppressed);
        }
    }

    private void ReportAndForgetPeerGates(MachineId id)
    {
        var swallowed = _sendFailureGate.Forget(id);
        if (swallowed > 0)
        {
            LogSendFailuresSuppressed(id, swallowed);
        }

        _deliveryFailureGate.Forget(id);
    }

    private void LogSendFailuresSuppressed(MachineId peerId, long suppressed) =>
        _logger.LogWarning(
            KvmLogEvents.SendFailuresSuppressed,
            "{Suppressed} send failure(s) to {PeerId} not reported in the last {WindowSeconds}s",
            suppressed, peerId, _sendFailureGate.Window.TotalSeconds);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        FlushSuppressedLogs(force: true);
        _seen.Dispose();
    }

    private enum RoutingDropReason
    {
        EchoGuard,
        UnknownTarget,
    }

    private sealed class SendStall(long startedAt)
    {
        public long StartedAt { get; } = startedAt;

        // Events the peer was skipped for; updated with Interlocked.
        public long Skipped;
    }

    /// <summary>
    /// Remote events seen in the last window, keyed on (origin, timestamp,
    /// sequence). Entries expire by the local time they were first seen, not
    /// by the sender's timestamp, so a peer whose clock is off neither stays
    /// in the cache forever nor slips past it.
    /// </summary>
    private sealed class OriginCache : IDisposable
    {
        private readonly ConcurrentDictionary<(MachineId Origin, long Ts, long Sequence), long> _entries = new();
        private readonly long _windowMs;
        private readonly Timer _sweeper;

        public OriginCache(TimeSpan window)
        {
            _windowMs = (long)window.TotalMilliseconds;
            _sweeper = new Timer(_ => Sweep(), null, window, window);
        }

        public bool ShouldDrop(InputEvent evt)
        {
            var key = (evt.Origin, evt.TimestampUnixNs, evt.Sequence);
            return !_entries.TryAdd(key, Environment.TickCount64);
        }

        private void Sweep()
        {
            var cutoff = Environment.TickCount64 - _windowMs;
            foreach (var (key, seenAt) in _entries)
            {
                if (seenAt < cutoff)
                {
                    _entries.TryRemove(key, out _);
                }
            }
        }

        public void Dispose() => _sweeper.Dispose();
    }
}
