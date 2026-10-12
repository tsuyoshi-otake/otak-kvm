using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Legacy.Crypto;

namespace OtakKvm.Transport.Legacy.Session;

/// <summary>
/// Long-running reconnect loop for a single legacy peer. On construction
/// the loop connects to the given <paramref name="host"/> by probing each
/// of the <see cref="LegacyConnectionCandidate"/>s in turn, invokes the
/// caller-supplied hook with the established <see cref="LegacyPeer"/>,
/// and waits for the peer's read pump to complete. On failure (connect-
/// time or mid-session) the loop sleeps with exponential backoff and
/// retries. This is the <b>main reliability win</b> over Microsoft Mouse
/// Without Borders — MWB's reconnect bails out after a handful of
/// failures; we retry forever with graceful backoff until the transport
/// is cancelled.
/// </summary>
/// <remarks>
/// <para>Auto-negotiation: supplying more than one candidate makes the
/// loop probe each in order (port + compat pairs), using whichever
/// accepts the handshake. The winning candidate is stuck first on the
/// next reconnect so steady-state reconnects don't pay the full probe
/// cost.</para>
/// <para>Backoff schedule (per-round delay): 1s, 2s, 4s, 8s, 16s, 30s-cap,
/// each spread by ±20 % so peers that dropped together do not redial
/// together. Every round that ends (a failed connect or a dropped session)
/// climbs one rung; only a session that stayed up for
/// <see cref="LegacyReconnectorOptions.HealthySession"/> or a
/// <see cref="NotifyNetworkResume"/> starts the ladder over, so a peer that
/// drops right after the handshake is not redialled every second.</para>
/// <para><see cref="NotifyNetworkResume"/> is meant to be wired up to
/// <c>Microsoft.Win32.SystemEvents.PowerModeChanged</c> on the Service
/// side — the reconnector itself stays cross-platform-neutral so the
/// test project can exercise it without Windows-only types.</para>
/// </remarks>
public sealed class LegacyReconnector : IAsyncDisposable
{
    private static readonly TimeSpan BackoffInitial = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan BackoffMax = TimeSpan.FromSeconds(30);
    private const double BackoffJitter = 0.2;

    private static readonly TimeSpan SingleCandidateTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ProbeCandidateTimeout = TimeSpan.FromSeconds(6);

    private readonly string _host;
    private readonly IReadOnlyList<LegacyConnectionCandidate> _candidates;
    private readonly Func<MwbCompat, LegacyPeerContext> _contextFactory;
    private readonly Func<LegacyPeer, CancellationToken, Task> _onConnected;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _healthySession;
    private readonly TimeSpan _wakeCoalescingWindow;
    private readonly CancellationTokenSource _cts = new();

    // At most one pending wake, so notifications never pile up into a run
    // of back-to-back rounds; a woken loop also drains the ones that land
    // within the coalescing window (see LegacyReconnectorOptions).
    private readonly SemaphoreSlim _wake = new(0, 1);

    // Owned by the loop thread; other threads only raise _resumeRequested,
    // which the loop consumes before it next picks a delay.
    private readonly ExponentialBackoff _backoff;
    private int _resumeRequested;
    private Task? _loop;
    private LegacyConnectionCandidate? _lastWinner;

    /// <summary>
    /// Single-candidate convenience constructor. Used for code paths where
    /// the caller already knows the exact (port, compat) pair to dial,
    /// e.g. a test harness or a peer added with all fields explicit.
    /// </summary>
    public LegacyReconnector(
        string host,
        int port,
        LegacyPeerContext context,
        Func<LegacyPeer, CancellationToken, Task> onConnected,
        ILogger? logger = null,
        LegacyReconnectorOptions? options = null)
        : this(
            host,
            [new LegacyConnectionCandidate(port, context.Compat)],
            _ => context,
            onConnected,
            logger,
            options)
    {
    }

    /// <summary>
    /// Multi-candidate constructor. Each round of the reconnect loop
    /// probes the candidates in order until one succeeds; the winner is
    /// remembered and tried first on subsequent reconnects.
    /// </summary>
    /// <param name="contextFactory">Builds a <see cref="LegacyPeerContext"/>
    /// for a given compat mode. Invoked per-candidate so that each probe
    /// uses a fresh context with the right <see cref="MwbCompat"/>.</param>
    public LegacyReconnector(
        string host,
        IReadOnlyList<LegacyConnectionCandidate> candidates,
        Func<MwbCompat, LegacyPeerContext> contextFactory,
        Func<LegacyPeer, CancellationToken, Task> onConnected,
        ILogger? logger = null,
        LegacyReconnectorOptions? options = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0)
        {
            throw new ArgumentException("At least one candidate is required", nameof(candidates));
        }

        _candidates = candidates;
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        _onConnected = onConnected ?? throw new ArgumentNullException(nameof(onConnected));
        _logger = logger ?? NullLogger.Instance;
        options ??= new LegacyReconnectorOptions();
        _time = options.TimeProvider;
        _healthySession = options.HealthySession;
        _wakeCoalescingWindow = options.WakeCoalescingWindow;
        _backoff = CreateBackoff(options.Random);
    }

    /// <summary>The backoff ladder with its jitter; internal so tests can check the spread.</summary>
    internal static ExponentialBackoff CreateBackoff(Func<double>? random) =>
        new(BackoffInitial, BackoffMax, BackoffJitter, random);

    public void Start()
    {
        if (_loop is not null)
        {
            throw new InvalidOperationException("Reconnector is already running.");
        }

        _loop = Task.Run(() => RunSupervisedAsync(_cts.Token));
    }

    /// <summary>
    /// Wraps the loop so its end is always logged: a loop that dies without
    /// a trace is exactly the failure the analysis tooling must be able to
    /// see (<see cref="KvmLogEvents.ReconnectLoopStopped"/>).
    /// </summary>
    private async Task RunSupervisedAsync(CancellationToken ct)
    {
        try
        {
            await RunLoopAsync(ct).ConfigureAwait(false);
            _logger.LogInformation(
                KvmLogEvents.ReconnectLoopStopped,
                "Legacy reconnector for {Host} stopped ({Reason})", _host, "Cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogError(
                KvmLogEvents.ReconnectLoopStopped,
                ex, "Legacy reconnector for {Host} stopped ({Reason})", _host, "Faulted");
            throw;
        }
    }

    /// <summary>
    /// Start the backoff ladder over and wake the loop if it is sleeping.
    /// Intended for a <c>PowerModeChanged</c> resume, a network change or
    /// the reconnect hotkey — MWB stays asleep for the full 60s retry
    /// window; we jump on the opportunity immediately. Calls that arrive
    /// together collapse into one early round. Safe from any thread, also
    /// after dispose.
    /// </summary>
    public void NotifyNetworkResume()
    {
        Volatile.Write(ref _resumeRequested, 1);
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A wake is already pending — this call adds nothing.
        }
        catch (ObjectDisposedException)
        {
            // The loop is gone; nothing to wake.
        }
    }

    private IEnumerable<LegacyConnectionCandidate> OrderedCandidates()
    {
        var winner = _lastWinner;
        if (winner is not null)
        {
            yield return winner.Value;
        }

        foreach (var c in _candidates)
        {
            if (winner is not null && c.Equals(winner.Value))
            {
                continue;
            }

            yield return c;
        }
    }

    private async Task<LegacyPeer?> TryConnectRoundAsync(CancellationToken ct)
    {
        // When only one candidate is configured we keep the historic
        // 60-second connect timeout so slow WANs still succeed. With
        // multiple candidates we cap each probe so the full round
        // completes within a sensible window even if one is totally
        // unroutable.
        var perCandidateTimeout = _candidates.Count == 1
            ? SingleCandidateTimeout
            : ProbeCandidateTimeout;

        foreach (var cand in OrderedCandidates())
        {
            if (ct.IsCancellationRequested)
            {
                return null;
            }

            _logger.LogDebug(
                KvmLogEvents.ReconnectCandidateProbing,
                "Legacy reconnector probing {Host}:{Port} [{Compat}]",
                _host, cand.Port, cand.Compat);

            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(perCandidateTimeout);

                var ctx = _contextFactory(cand.Compat);
                var peer = await LegacyPeer.ConnectAsync(
                    _host, cand.Port, ctx, _logger, probeCts.Token).ConfigureAwait(false);

                _lastWinner = cand;
                return peer;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(
                    KvmLogEvents.ReconnectCandidateRejected,
                    ex,
                    "Legacy reconnector candidate {Host}:{Port} [{Compat}] did not accept",
                    _host, cand.Port, cand.Compat);
            }
        }

        return null;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        // Rounds that failed since the last successful connect: the number
        // the logs call "Attempt" (1-based on a round, 0 after a clean
        // drop). Unlike the backoff-ladder index it keeps counting past the
        // 30 s cap, so a long outage is measurable. Loop-thread only.
        var failedRounds = 0;
        while (!ct.IsCancellationRequested)
        {
            LegacyPeer? peer = null;
            long? connectedAt = null;
            try
            {
                _logger.LogInformation(
                    KvmLogEvents.ReconnectAttemptStarted,
                    "Legacy reconnector connecting to {Host} (attempt {Attempt}, {Candidates} candidate(s))",
                    _host, failedRounds + 1, _candidates.Count);

                peer = await TryConnectRoundAsync(ct).ConfigureAwait(false);
                if (peer is null)
                {
                    throw new InvalidOperationException("No candidate accepted the connection");
                }

                connectedAt = _time.GetTimestamp();
                _logger.LogInformation(
                    KvmLogEvents.ReconnectConnected,
                    "Legacy reconnector connected to {Host} on attempt {Attempt}: peer {PeerId} '{Name}'",
                    _host, failedRounds + 1, peer.Id, peer.DisplayName);
                failedRounds = 0;

                await _onConnected(peer, ct).ConfigureAwait(false);

                // Hand off to the peer's lifetime. The read pump's
                // finally-block completes the Incoming channel on a clean
                // FIN; but if the OS hangs the kernel read (heavy CPU
                // contention) we might never observe the FIN. Poll the
                // socket as a belt-and-braces drop detector.
                await WaitForPeerDropAsync(peer, ct).ConfigureAwait(false);
                _logger.LogInformation(
                    KvmLogEvents.ReconnectPeerDropped,
                    "Legacy reconnector: peer {PeerId} dropped", peer.Id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                failedRounds++;

                // The stack is identical every round of an outage: keep it
                // for the first failure, then only the message.
                if (failedRounds == 1)
                {
                    _logger.LogWarning(
                        KvmLogEvents.ReconnectAttemptFailed,
                        ex,
                        "Legacy reconnector attempt {Attempt} for {Host} failed (all candidates): {Error}",
                        failedRounds, _host, ex.Message);
                }
                else
                {
                    _logger.LogWarning(
                        KvmLogEvents.ReconnectAttemptFailed,
                        "Legacy reconnector attempt {Attempt} for {Host} failed (all candidates): {Error}",
                        failedRounds, _host, ex.Message);
                }
            }
            finally
            {
                // A teardown failure must never end the loop: before this
                // guard, a reset socket made DisposeAsync throw out of the
                // finally, the unobserved loop task died, and the peer was
                // never redialled until the service restarted.
                if (peer is not null)
                {
                    try
                    {
                        await peer.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(
                            KvmLogEvents.ReconnectDisposeFailed,
                            ex, "Legacy reconnector: dispose of peer {PeerId} for {Host} failed", peer.Id, _host);
                    }
                }
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            // Only a session that lasted is a recovery; one that dropped
            // right after the handshake is another rung on the ladder.
            if (connectedAt is { } since && _time.GetElapsedTime(since) >= _healthySession)
            {
                _backoff.Reset();
            }

            if (Interlocked.Exchange(ref _resumeRequested, 0) == 1)
            {
                _backoff.Reset();
            }

            var delay = _backoff.NextDelay();

            _logger.LogInformation(
                KvmLogEvents.ReconnectBackoff,
                "Legacy reconnector for {Host} sleeping {DelayMs} ms before retry (attempt {Attempt} ended)",
                _host, (long)delay.TotalMilliseconds, failedRounds);

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                // Wait EITHER for the backoff delay, OR for a resume
                // notification that cuts the wait short.
                var delayTask = Task.Delay(delay, _time, delayCts.Token);
                var wakeTask = _wake.WaitAsync(delayCts.Token);
                var winner = await Task.WhenAny(delayTask, wakeTask).ConfigureAwait(false);
                delayCts.Cancel();

                if (winner == wakeTask)
                {
                    _logger.LogInformation(
                        KvmLogEvents.ReconnectWoken,
                        "Legacy reconnector for {Host} woken by NotifyNetworkResume", _host);

                    // The rest of a burst joins this round instead of
                    // queueing another one behind it.
                    await Task.Delay(_wakeCoalescingWindow, _time, ct).ConfigureAwait(false);
                    while (_wake.Wait(0))
                    {
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                // Either path got cancelled — either way, loop again.
            }
        }
    }

    private static async Task WaitForPeerDropAsync(LegacyPeer peer, CancellationToken ct)
    {
        var pollInterval = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            var winner = await Task.WhenAny(
                peer.Incoming.Completion,
                Task.Delay(pollInterval, ct)).ConfigureAwait(false);

            if (winner == peer.Incoming.Completion)
            {
                return;
            }

            if (!peer.IsTcpConnected)
            {
                // Kernel hasn't delivered FIN to the blocked read yet. Return
                // so the caller's finally disposes the peer; LegacyPeer's
                // teardown is bounded (it closes the socket to unblock a
                // wedged pump) and idempotent.
                return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch
            {
                // already logged
            }
        }

        _cts.Dispose();
        _wake.Dispose();
    }
}

/// <summary>
/// One port/compat pair the reconnector will probe in order. Use a list
/// of these to auto-detect which MWB variant a peer is actually running.
/// </summary>
public readonly record struct LegacyConnectionCandidate(int Port, MwbCompat Compat);
