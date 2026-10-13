using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Bridge;

/// <summary>
/// Glues <see cref="IPeer"/> instances to the shared
/// <see cref="PacketRouter"/>. For each attached session the bridge runs a
/// pump task that drains the session's <see cref="IPeer.Incoming"/> channel
/// and hands every event to
/// <see cref="PacketRouter.DispatchRemoteAsync"/>. TTL loop prevention and
/// fan-out to sibling peers live in the router.
/// </summary>
/// <remarks>
/// <para>Peers can come and go dynamically (mDNS discovery, MWB reconnects);
/// callers invoke <see cref="AttachPeer"/> as sessions are established.</para>
/// <para>A machine can have two live sessions (#46): MWB keeps one
/// connection it dialled and one it accepted to each machine, and writes
/// every packet to both. The first session is the primary, the one in the
/// router; the second is its standby. Both pumps run; an event is delivered
/// once, as coming from the primary, whichever session brought it first
/// (<see cref="RecentEventKeys"/>). When the primary is lost the standby
/// takes its place in the router without the machine leaving it. A third
/// live session is refused.</para>
/// <para>A machine leaves the router on exactly one of three paths, each of
/// which raises <see cref="PeerDetached"/> once for the primary session
/// that left:</para>
/// <list type="bullet">
/// <item>Connection loss — its <see cref="IPeer.Incoming"/> channel
///       completes (both transports complete it when the session dies). A
///       live standby is promoted first, so the machine stays routed.</item>
/// <item>Replacement — a newer session with the same id attaches while the
///       primary is already <see cref="PeerState.Lost"/>.</item>
/// <item>Explicit <see cref="DetachPeerAsync"/> (tests; the service relies
///       on the first two).</item>
/// </list>
/// <para>A standby that leaves raises no <see cref="PeerDetached"/>: it was
/// never in the router, and its events were attributed to the primary.</para>
/// <para>Ownership: the bridge disposes a session only when it was attached
/// with <c>disposeOnDetach: true</c> (inbound sessions nobody else owns).
/// Outbound sessions stay owned by their reconnector.</para>
/// <para>Shutting the service down cancels every pump and disposes owned
/// sessions.</para>
/// </remarks>
public sealed class BridgeService : IAsyncDisposable
{
    private readonly PacketRouter _router;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    // Guarded by _membershipGate, together with every entry's fields and every
    // pump's Sessions. The bridge is the only writer of the router's peers.
    private readonly Dictionary<MachineId, MachineSessions> _machines = [];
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
        _time = timeProvider ?? TimeProvider.System;
        _routeFailureGate = new LogRateLimiter<MachineId>(PacketRouter.DefaultLogWindow, timeProvider);
    }

    /// <summary>Why a session left the bridge; carried on the <c>PeerDetached</c> log line.</summary>
    private enum DetachReason
    {
        PumpCompleted,
        Explicit,
        Replaced,
        Shutdown,
        StandbyLost,
        StandbyReplaced,
    }

    /// <summary>
    /// Raised after a primary session has left the router (connection loss,
    /// replacement, or explicit detach); the machine may still be routed
    /// through its promoted standby. Invoked on a pool thread; handlers must
    /// not block.
    /// </summary>
    public event Action<IPeer>? PeerDetached;

    /// <summary>
    /// Register a freshly-established session. The first session of a
    /// machine is added to the router; a second live one becomes its
    /// standby. Starts draining its incoming channel either way. A session
    /// with the same id that is already <see cref="PeerState.Lost"/> is
    /// replaced (a Lost primary by its live standby when it has one); with a
    /// live primary and a live standby this throws.
    /// </summary>
    /// <param name="disposeOnDetach">
    /// True when the bridge owns the session's lifetime and must dispose it
    /// once it leaves the bridge.
    /// </param>
    public void AttachPeer(IPeer peer, bool disposeOnDetach = false)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var pump = new PeerPump(peer, disposeOnDetach, DeliverAsync, _logger, _routeFailureGate, OnPumpCompleted);
        PeerPump? replacedPrimary = null;
        PeerPump? replacedStandby = null;
        PeerPump? promoted = null;
        MachineSessions? continuing = null;
        var asStandby = false;
        lock (_membershipGate)
        {
            if (!_machines.TryGetValue(peer.Id, out var sessions))
            {
                _router.AddPeer(peer);
                AddEntry(pump);
            }
            else
            {
                if (sessions.Holds(peer))
                {
                    throw new InvalidOperationException($"Peer {peer.Id} is already attached.");
                }

                var primaryLost = sessions.Primary.Peer.State == PeerState.Lost;
                var standbyLost = sessions.Standby is { } s && s.Peer.State == PeerState.Lost;
                if (!primaryLost && sessions.Standby is not null && !standbyLost)
                {
                    throw new InvalidOperationException(
                        $"Peer {peer.Id} already has a primary and a standby session.");
                }

                if (standbyLost)
                {
                    replacedStandby = sessions.Standby!;
                    replacedStandby.Sessions = null;
                    sessions.Standby = null;
                }

                if (!primaryLost)
                {
                    SetStandby(sessions, pump);
                    asStandby = true;
                }
                else if (sessions.Standby is { } standby)
                {
                    // The live standby takes the Lost primary's place; the
                    // new session waits in its own.
                    replacedPrimary = sessions.Primary;
                    Promote(sessions);
                    promoted = standby;
                    continuing = sessions;
                    SetStandby(sessions, pump);
                    asStandby = true;
                }
                else
                {
                    replacedPrimary = sessions.Primary;
                    replacedPrimary.Sessions = null;
                    var swapped = _router.ReplacePeer(replacedPrimary.Peer, peer);
                    Debug.Assert(swapped, "The bridge is the only writer of the router's peers.");
                    _machines.Remove(peer.Id);
                    AddEntry(pump);
                }
            }
        }

        pump.Start(_cts.Token);
        if (asStandby)
        {
            _logger.LogInformation(
                KvmLogEvents.PeerStandby,
                "Bridge attached peer {PeerId} ({Kind}) '{Name}' {Direction} {Endpoint} as standby: a live session with this id is attached (bridgeOwned={DisposeOnDetach})",
                peer.Id, peer.Kind, peer.DisplayName, peer.Direction, peer.RemoteEndpoint, disposeOnDetach);
        }
        else
        {
            _logger.LogInformation(
                KvmLogEvents.PeerAttached,
                "Bridge attached peer {PeerId} ({Kind}) '{Name}' {Direction} {Endpoint} (bridgeOwned={DisposeOnDetach})",
                peer.Id, peer.Kind, peer.DisplayName, peer.Direction, peer.RemoteEndpoint, disposeOnDetach);
        }

        if (replacedStandby is not null)
        {
            LogDetached(peer.Id, DetachReason.StandbyReplaced);
            _ = FinishStandbyDetachAsync(replacedStandby, stopPump: true);
        }

        if (replacedPrimary is not null)
        {
            LogDetached(peer.Id, DetachReason.Replaced);
            if (promoted is not null)
            {
                LogPromoted(promoted, DetachReason.Replaced);
            }

            _ = FinishDetachAsync(replacedPrimary, stopPump: true, continuing);
        }
    }

    /// <summary>
    /// Detach a machine explicitly: both of its sessions. Stops their pumps,
    /// removes the machine from the router and raises
    /// <see cref="PeerDetached"/> for the primary; disposes a session only if
    /// it was attached with <c>disposeOnDetach: true</c>.
    /// </summary>
    internal async ValueTask DetachPeerAsync(MachineId id)
    {
        MachineSessions? sessions;
        lock (_membershipGate)
        {
            if (!_machines.Remove(id, out sessions))
            {
                return;
            }

            _router.RemovePeer(sessions.Primary.Peer);
            sessions.Primary.Sessions = null;
            if (sessions.Standby is not null)
            {
                sessions.Standby.Sessions = null;
            }
        }

        if (sessions.Standby is not null)
        {
            await FinishStandbyDetachAsync(sessions.Standby, stopPump: true).ConfigureAwait(false);
            LogDetached(id, DetachReason.Explicit);
        }

        await FinishDetachAsync(sessions.Primary, stopPump: true, continuing: null).ConfigureAwait(false);
        LogDetached(id, DetachReason.Explicit);
    }

    /// <summary>
    /// Called by a pump whose session's Incoming channel completed. A pump
    /// no longer in an entry (replaced or explicitly detached) is ignored:
    /// that path owns the notification, and a late completion of an old
    /// session never evicts a newer one with the same id.
    /// </summary>
    private void OnPumpCompleted(PeerPump pump)
    {
        var wasStandby = false;
        PeerPump? promoted = null;
        PeerPump? lostStandby = null;
        MachineSessions? continuing = null;
        lock (_membershipGate)
        {
            var sessions = pump.Sessions;
            if (sessions is null)
            {
                return;
            }

            pump.Sessions = null;
            if (ReferenceEquals(sessions.Standby, pump))
            {
                sessions.Standby = null;
                wasStandby = true;
            }
            else if (sessions.Standby is { } standby && standby.Peer.State != PeerState.Lost)
            {
                Promote(sessions);
                promoted = standby;
                continuing = sessions;
            }
            else
            {
                lostStandby = sessions.Standby;
                if (lostStandby is not null)
                {
                    lostStandby.Sessions = null;
                }

                _machines.Remove(pump.Peer.Id);
                _router.RemovePeer(pump.Peer);
            }
        }

        if (wasStandby)
        {
            LogDetached(pump.Peer.Id, DetachReason.StandbyLost);
            _ = FinishStandbyDetachAsync(pump, stopPump: false);
            return;
        }

        LogDetached(pump.Peer.Id, DetachReason.PumpCompleted);
        if (promoted is not null)
        {
            LogPromoted(promoted, DetachReason.PumpCompleted);
        }

        if (lostStandby is not null)
        {
            LogDetached(pump.Peer.Id, DetachReason.StandbyLost);
            _ = FinishStandbyDetachAsync(lostStandby, stopPump: true);
        }

        _ = FinishDetachAsync(pump, stopPump: false, continuing);
    }

    /// <summary>
    /// Routes <paramref name="evt"/> from <paramref name="pump"/>'s session
    /// as coming from its machine's primary session. One machine's sessions
    /// dispatch one at a time, so the copy of an event that both bring is
    /// recognised, and a promotion waits for a delivery in progress.
    /// </summary>
    private async ValueTask DeliverAsync(PeerPump pump, InputEvent evt, CancellationToken ct)
    {
        MachineSessions? sessions;
        lock (_membershipGate)
        {
            sessions = pump.Sessions;
        }

        if (sessions is null)
        {
            return;
        }

        await sessions.DispatchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IPeer source;
            lock (_membershipGate)
            {
                if (!ReferenceEquals(pump.Sessions, sessions))
                {
                    return;
                }

                // Only sessions that overlapped can bring copies: a single
                // session may carry an origin that numbered its events again.
                if (!sessions.Recent.Record(evt) && sessions.Overlapped)
                {
                    return;
                }

                source = sessions.Primary.Peer;
            }

            await _router.DispatchRemoteAsync(source, evt, ct).ConfigureAwait(false);
        }
        finally
        {
            sessions.DispatchGate.Release();
        }
    }

    // Under _membershipGate.
    private void AddEntry(PeerPump primary)
    {
        var sessions = new MachineSessions(primary, new RecentEventKeys(_time));
        _machines.Add(primary.Peer.Id, sessions);
        primary.Sessions = sessions;
    }

    // Under _membershipGate.
    private static void SetStandby(MachineSessions sessions, PeerPump standby)
    {
        sessions.Standby = standby;
        sessions.Overlapped = true;
        standby.Sessions = sessions;
    }

    // Under _membershipGate: the standby replaces the primary in the router
    // in one step, so the machine never looks unreachable in between.
    private void Promote(MachineSessions sessions)
    {
        var old = sessions.Primary;
        var standby = sessions.Standby!;
        var swapped = _router.ReplacePeer(old.Peer, standby.Peer);
        Debug.Assert(swapped, "The bridge is the only writer of the router's peers.");
        old.Sessions = null;
        sessions.Primary = standby;
        sessions.Standby = null;
    }

    private void LogDetached(MachineId id, DetachReason reason)
    {
        switch (reason)
        {
            case DetachReason.PumpCompleted or DetachReason.StandbyLost:
                _logger.LogInformation(
                    KvmLogEvents.PeerDetached, "Bridge detached peer {PeerId} ({Reason}: connection lost)", id, reason);
                break;
            case DetachReason.Replaced or DetachReason.StandbyReplaced:
                _logger.LogInformation(
                    KvmLogEvents.PeerDetached, "Bridge detached peer {PeerId} ({Reason}: a newer session attached)", id, reason);
                break;
            case DetachReason.Shutdown:
                _logger.LogInformation(
                    KvmLogEvents.PeerDetached, "Bridge detached peer {PeerId} ({Reason}: bridge stopping)", id, reason);
                break;
            default:
                _logger.LogInformation(
                    KvmLogEvents.PeerDetached, "Bridge detached peer {PeerId} ({Reason})", id, reason);
                break;
        }
    }

    private void LogPromoted(PeerPump promoted, DetachReason reason) =>
        _logger.LogInformation(
            KvmLogEvents.PeerPromoted,
            "Bridge promoted the standby session of peer {PeerId} {Direction} {Endpoint} to primary ({Reason})",
            promoted.Peer.Id, promoted.Peer.Direction, promoted.Peer.RemoteEndpoint, reason);

    private async Task FinishDetachAsync(PeerPump pump, bool stopPump, MachineSessions? continuing)
    {
        if (stopPump)
        {
            await pump.StopAsync().ConfigureAwait(false);
        }
        else
        {
            pump.ReleaseResources();
        }

        if (continuing is not null)
        {
            // A delivery the standby started while this session was still the
            // primary carries it as the source. Let it finish, so PeerDetached
            // handlers (held keys) never miss an event attributed to it.
            await continuing.DispatchGate.WaitAsync().ConfigureAwait(false);
            continuing.DispatchGate.Release();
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

    private async Task FinishStandbyDetachAsync(PeerPump pump, bool stopPump)
    {
        if (stopPump)
        {
            await pump.StopAsync().ConfigureAwait(false);
        }
        else
        {
            pump.ReleaseResources();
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

        List<PeerPump> pumps = [];
        lock (_membershipGate)
        {
            foreach (var sessions in _machines.Values)
            {
                _router.RemovePeer(sessions.Primary.Peer);
                sessions.Primary.Sessions = null;
                pumps.Add(sessions.Primary);
                if (sessions.Standby is not null)
                {
                    sessions.Standby.Sessions = null;
                    pumps.Add(sessions.Standby);
                }
            }

            _machines.Clear();
        }

        foreach (var pump in pumps)
        {
            LogDetached(pump.Peer.Id, DetachReason.Shutdown);
            await pump.StopAsync().ConfigureAwait(false);
            if (pump.DisposeOnDetach)
            {
                await DisposePeerSafeAsync(pump.Peer).ConfigureAwait(false);
            }
        }

        _cts.Dispose();
    }

    /// <summary>
    /// The sessions of one machine. All fields are guarded by the bridge's
    /// membership lock; <see cref="DispatchGate"/> serialises their
    /// deliveries.
    /// </summary>
    private sealed class MachineSessions(PeerPump primary, RecentEventKeys recent)
    {
        /// <summary>The session in the router; every event is attributed to it.</summary>
        public PeerPump Primary { get; set; } = primary;

        /// <summary>A second live session, or null.</summary>
        public PeerPump? Standby { get; set; }

        /// <summary>True once two sessions ran at the same time: copies are possible.</summary>
        public bool Overlapped { get; set; }

        public SemaphoreSlim DispatchGate { get; } = new(1, 1);

        public RecentEventKeys Recent { get; } = recent;

        public bool Holds(IPeer peer) =>
            ReferenceEquals(Primary.Peer, peer) || ReferenceEquals(Standby?.Peer, peer);
    }

    private sealed class PeerPump
    {
        private readonly Func<PeerPump, InputEvent, CancellationToken, ValueTask> _deliver;
        private readonly ILogger _logger;
        private readonly LogRateLimiter<MachineId> _routeFailureGate;
        private readonly Action<PeerPump> _onCompleted;
        private readonly CancellationTokenSource _cts = new();
        private CancellationTokenSource? _linked;
        private Task? _task;

        public PeerPump(
            IPeer peer,
            bool disposeOnDetach,
            Func<PeerPump, InputEvent, CancellationToken, ValueTask> deliver,
            ILogger logger,
            LogRateLimiter<MachineId> routeFailureGate,
            Action<PeerPump> onCompleted)
        {
            Peer = peer;
            DisposeOnDetach = disposeOnDetach;
            _deliver = deliver;
            _logger = logger;
            _routeFailureGate = routeFailureGate;
            _onCompleted = onCompleted;
        }

        public IPeer Peer { get; }

        public bool DisposeOnDetach { get; }

        /// <summary>The entry this session belongs to; null once it left. Guarded by the bridge's membership lock.</summary>
        public MachineSessions? Sessions { get; set; }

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
                        await _deliver(this, evt, ct).ConfigureAwait(false);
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
