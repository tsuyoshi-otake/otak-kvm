using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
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
/// cost. <see cref="LegacyReconnectorOptions.InitialWinner"/> and
/// <see cref="LegacyReconnectorOptions.WinnerChanged"/> carry it across
/// restarts.</para>
/// <para>Addresses: each round looks the host up once
/// (<see cref="LegacyReconnectorOptions.Resolver"/>) and every candidate
/// dials those addresses. The address of the last session leads while the
/// lookup still returns it, and is dialled alone when the lookup fails, so
/// a flaky LLMNR / mDNS answer no longer blocks a peer that is up.</para>
/// <para>Backoff schedule (per-round delay): 1s, 2s, 4s, 8s, 16s, 30s-cap,
/// each spread by ±20 % so peers that dropped together do not redial
/// together. Every round that ends (a failed connect or a dropped session)
/// climbs one rung; only a session that stayed up for
/// <see cref="LegacyReconnectorOptions.HealthySession"/> or a
/// <see cref="NotifyNetworkResume"/> starts the ladder over, so a peer that
/// drops right after the handshake is not redialled every second.</para>
/// <para>Logging during an outage (#16): the first failed round, a round
/// after a wake and a round whose Reason changed log as before; the other
/// rounds of the same outage log at Trace, without stacks, and a
/// <see cref="KvmLogEvents.ReconnectStillFailing"/> line every 10 minutes
/// says the peer is still down. A 10-hour outage used to write about
/// 1,200 identical rounds at Debug and above.</para>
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

    /// <summary>How often a long outage logs <see cref="KvmLogEvents.ReconnectStillFailing"/>.</summary>
    internal static readonly TimeSpan StillFailingInterval = TimeSpan.FromMinutes(10);

    private readonly string _host;
    private readonly IReadOnlyList<LegacyConnectionCandidate> _candidates;
    private readonly Func<MwbCompat, LegacyPeerContext> _contextFactory;
    private readonly Func<LegacyPeer, CancellationToken, Task> _onConnected;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _healthySession;
    private readonly TimeSpan _wakeCoalescingWindow;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolver;
    private readonly TimeSpan _resolveTimeout;
    private readonly Action<LegacyConnectionCandidate, IPAddress>? _winnerChanged;
    private readonly ILinkStatusSink? _status;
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

    // The address the last session ran on (zone id included); loop-thread only.
    private IPAddress? _lastGoodAddress;

    // How the current round logs its per-candidate lines; loop-thread only.
    private RoundVerbosity _verbosity;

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
        _resolver = options.Resolver ?? Dns.GetHostAddressesAsync;
        _resolveTimeout = options.ResolveTimeout;
        _winnerChanged = options.WinnerChanged;
        _status = options.Status;
        _lastWinner = options.InitialWinner is { } remembered && candidates.Contains(remembered)
            ? remembered
            : null;
        _lastGoodAddress = options.InitialAddress;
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

    private async Task<RoundWinner> ConnectRoundAsync(CancellationToken ct)
    {
        // When only one candidate is configured we keep the historic
        // 60-second connect timeout so slow WANs still succeed. With
        // multiple candidates we cap each probe so the full round
        // completes within a sensible window even if one is totally
        // unroutable.
        var perCandidateTimeout = _candidates.Count == 1
            ? SingleCandidateTimeout
            : ProbeCandidateTimeout;

        // One lookup per round: a flaky LLMNR / mDNS answer used to cost
        // every candidate its own 2.5 s failure.
        _status?.Resolving();
        var (addresses, resolveError) = await ResolveAsync(ct).ConfigureAwait(false);
        if (addresses.Count == 0)
        {
            throw new ReconnectRoundFailedException(
                LegacyConnectFailure.NameResolution,
                $"Name resolution for {_host} failed and no address has worked yet: {resolveError?.Message}",
                resolveError);
        }

        var furthest = LegacyConnectFailure.Other;
        Exception? furthestError = null;

        // An endpoint that refused or timed out will not answer another
        // compat in the same round, so each one is dialled at most once.
        var deadEndpoints = new HashSet<IPEndPoint>();
        foreach (var cand in OrderedCandidates())
        {
            foreach (var address in addresses)
            {
                ct.ThrowIfCancellationRequested();
                var endpoint = new IPEndPoint(address, cand.Port);
                if (deadEndpoints.Contains(endpoint))
                {
                    continue;
                }

                _logger.Log(
                    _verbosity == RoundVerbosity.Quiet ? LogLevel.Trace : LogLevel.Debug,
                    KvmLogEvents.ReconnectCandidateProbing,
                    "Legacy reconnector probing {Host} at {Address} port {Port} [{Compat}]",
                    _host, address.ToString(), cand.Port, cand.Compat);

                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(perCandidateTimeout);

                var tcp = LegacyPeer.NewClientSocket(address.AddressFamily);
                try
                {
                    _status?.Connecting();
                    await tcp.ConnectAsync(endpoint, probeCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    tcp.Dispose();
                    deadEndpoints.Add(endpoint);
                    Reject(address, cand, ClassifyTcpFailure(ex), ex);
                    continue;
                }
                catch
                {
                    tcp.Dispose();
                    throw;
                }

                try
                {
                    _status?.Handshaking();
                    var peer = await LegacyPeer.HandshakeAsClientAsync(
                        tcp, _host, _contextFactory(cand.Compat), _logger, probeCts.Token).ConfigureAwait(false);
                    RecordWinner(cand, address);
                    return new RoundWinner(peer, endpoint, cand.Compat);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // The address answered; only this compat (or the code) is wrong.
                    Reject(address, cand, LegacyConnectFailure.Handshake, ex);
                }
            }
        }

        var detail = resolveError is null
            ? string.Empty
            : $"; name resolution failed ({resolveError.Message}), dialled the last address that worked";
        throw new ReconnectRoundFailedException(
            furthest,
            $"No candidate accepted the connection ({furthest}): {furthestError?.Message}{detail}",
            furthestError);

        void Reject(IPAddress address, LegacyConnectionCandidate cand, LegacyConnectFailure reason, Exception ex)
        {
            // The stacks repeat every round: only the outage's first keeps them.
            _logger.Log(
                _verbosity == RoundVerbosity.Quiet ? LogLevel.Trace : LogLevel.Debug,
                KvmLogEvents.ReconnectCandidateRejected,
                _verbosity == RoundVerbosity.Full ? ex : null,
                "Legacy reconnector candidate {Host} at {Address} port {Port} [{Compat}] did not accept ({Reason})",
                _host, address.ToString(), cand.Port, cand.Compat, reason);

            // The round reports the furthest stage any attempt reached. Of the
            // schemes tried, only PowerToys 0.103's can tell a wrong security
            // code from a wrong scheme, so that answer is not overwritten.
            if (reason > furthest || (reason == furthest && furthestError is not AuthenticationTagMismatchException))
            {
                furthest = reason;
                furthestError = ex;
            }
        }
    }

    private void RecordWinner(LegacyConnectionCandidate cand, IPAddress address)
    {
        var changed = _lastWinner != cand || !address.Equals(_lastGoodAddress);
        _lastWinner = cand;
        _lastGoodAddress = address;
        if (!changed || _winnerChanged is null)
        {
            return;
        }

        try
        {
            _winnerChanged(cand, address);
        }
        catch (Exception ex)
        {
            // Remembering the winner is an optimisation for the next start;
            // the session that just came up must not pay for it.
            _logger.LogWarning(
                ex, "Legacy reconnector for {Host} could not report its new endpoint", _host);
        }
    }

    /// <summary>
    /// The addresses this round dials, best first. Falls back to the last
    /// address that worked when the lookup fails or times out.
    /// </summary>
    private async Task<(IReadOnlyList<IPAddress> Addresses, Exception? Error)> ResolveAsync(CancellationToken ct)
    {
        if (AddressLiteral(_host) is { } literal)
        {
            return ([literal], null);
        }

        Exception error;
        try
        {
            using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            resolveCts.CancelAfter(_resolveTimeout);
            var fresh = await _resolver(_host, resolveCts.Token)
                .WaitAsync(resolveCts.Token).ConfigureAwait(false);
            var usable = fresh
                .Where(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                .Distinct()
                .ToArray();
            if (usable.Length > 0)
            {
                return (OrderAddresses(usable, _lastGoodAddress), null);
            }

            error = new InvalidOperationException($"{_host} resolved to no IPv4 or IPv6 address");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            error = new TimeoutException(
                $"Name resolution for {_host} took longer than {(long)_resolveTimeout.TotalMilliseconds} ms");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = ex;
        }

        var fallback = _lastGoodAddress;
        _logger.Log(
            _verbosity == RoundVerbosity.Quiet ? LogLevel.Trace : LogLevel.Information,
            KvmLogEvents.ReconnectResolveFailed,
            "Legacy reconnector could not resolve {Host}: {Error} (falling back to {Fallback})",
            _host, error.Message, fallback?.ToString() ?? "none");
        return (fallback is null ? [] : [fallback], error);
    }

    /// <summary>
    /// Fresh lookup results come first and win: the last good address leads
    /// only while the lookup still returns it. An IPv6 link-local address
    /// whose zone id changed is a different address, so the stale one is
    /// dropped instead of being dialled on the wrong interface.
    /// </summary>
    internal static IReadOnlyList<IPAddress> OrderAddresses(IReadOnlyList<IPAddress> fresh, IPAddress? lastGood)
    {
        if (lastGood is null || !fresh.Contains(lastGood))
        {
            return fresh;
        }

        return [lastGood, .. fresh.Where(a => !a.Equals(lastGood))];
    }

    /// <summary>How far a failed TCP connect got, for the round's Reason.</summary>
    internal static LegacyConnectFailure ClassifyTcpFailure(Exception ex) => ex switch
    {
        OperationCanceledException => LegacyConnectFailure.Timeout,
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => LegacyConnectFailure.Refused,
        SocketException { SocketErrorCode: SocketError.TimedOut } => LegacyConnectFailure.Timeout,
        SocketException
        {
            SocketErrorCode: SocketError.HostUnreachable or SocketError.NetworkUnreachable
                or SocketError.HostDown or SocketError.NetworkDown or SocketError.AddressNotAvailable,
        } => LegacyConnectFailure.Unreachable,
        _ => LegacyConnectFailure.Other,
    };

    /// <summary>The round's furthest stage as the connection status reports it.</summary>
    internal static LinkErrorKind ToLinkError(LegacyConnectFailure reason) => reason switch
    {
        LegacyConnectFailure.NameResolution => LinkErrorKind.NameResolution,
        LegacyConnectFailure.Unreachable => LinkErrorKind.Unreachable,
        LegacyConnectFailure.Timeout => LinkErrorKind.Timeout,
        LegacyConnectFailure.Refused => LinkErrorKind.Refused,
        LegacyConnectFailure.Handshake => LinkErrorKind.Handshake,
        _ => LinkErrorKind.Other,
    };

    // A host written as an address is dialled as is. The shape check keeps
    // a numeric host name such as "1234" from parsing as 0.0.4.210.
    private static IPAddress? AddressLiteral(string host) =>
        (host.Contains(':') || host.Count(c => c == '.') == 3) && IPAddress.TryParse(host, out var address)
            ? address
            : null;

    private async Task RunLoopAsync(CancellationToken ct)
    {
        // Rounds that failed since the last successful connect: the number
        // the logs call "Attempt" (1-based on a round, 0 after a clean
        // drop). Unlike the backoff-ladder index it keeps counting past the
        // 30 s cap, so a long outage is measurable. Loop-thread only.
        var failedRounds = 0;

        // The outage's bookkeeping for the quiet logging (#16): a wake
        // makes the next round loud, a changed Reason makes its failure
        // loud, and the summary is due every StillFailingInterval of
        // downtime. Loop-thread only.
        var woken = false;
        long outageStartedAt = 0;
        var nextSummary = StillFailingInterval;
        LegacyConnectFailure? lastReason = null;
        while (!ct.IsCancellationRequested)
        {
            LegacyPeer? peer = null;
            long? connectedAt = null;
            var roundStartedAt = _time.GetTimestamp();
            _verbosity = failedRounds == 0
                ? RoundVerbosity.Full
                : woken ? RoundVerbosity.NoStacks : RoundVerbosity.Quiet;
            woken = false;
            var quiet = _verbosity == RoundVerbosity.Quiet;
            try
            {
                _logger.Log(
                    quiet ? LogLevel.Trace : LogLevel.Information,
                    KvmLogEvents.ReconnectAttemptStarted,
                    "Legacy reconnector connecting to {Host} (attempt {Attempt}, {Candidates} candidate(s))",
                    _host, failedRounds + 1, _candidates.Count);

                var winner = await ConnectRoundAsync(ct).ConfigureAwait(false);
                peer = winner.Peer;

                connectedAt = _time.GetTimestamp();
                _logger.LogInformation(
                    KvmLogEvents.ReconnectConnected,
                    "Legacy reconnector connected to {Host} at {Address} port {Port} [{Compat}] on attempt {Attempt}: peer {PeerId} '{Name}'",
                    _host, winner.Endpoint.Address.ToString(), winner.Endpoint.Port, winner.Compat, failedRounds + 1, peer.Id, peer.DisplayName);
                failedRounds = 0;
                _status?.Connected();

                await _onConnected(peer, ct).ConfigureAwait(false);

                // Hand off to the peer's lifetime. The read pump's
                // finally-block completes the Incoming channel on a clean
                // FIN; but if the OS hangs the kernel read (heavy CPU
                // contention) we might never observe the FIN. Poll the
                // socket as a belt-and-braces drop detector.
                var detectedBy = await WaitForPeerDropAsync(
                    peer.Incoming.Completion, () => peer.IsTcpConnected, DropPollInterval, ct).ConfigureAwait(false);
                _logger.LogInformation(
                    KvmLogEvents.ReconnectPeerDropped,
                    "Legacy reconnector: peer {PeerId} dropped (seen by {DetectedBy})", peer.Id, detectedBy);
                _status?.Dropped($"Session ended (seen by {detectedBy})");
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // Stopping, whatever the round threw: a dispose that lands
                // mid-handshake or mid-session tears the socket down, and
                // the write or read under it fails with an IOException, not
                // a cancellation. That is not a failed round; counting it
                // logged a 1015 Warning (Reason Other) at every shutdown.
                return;
            }
            catch (Exception ex)
            {
                failedRounds++;
                if (failedRounds == 1)
                {
                    outageStartedAt = roundStartedAt;
                    nextSummary = StillFailingInterval;
                }

                var reason = ex is ReconnectRoundFailedException round
                    ? round.Reason
                    : LegacyConnectFailure.Other;
                _status?.Failed(ToLinkError(reason), ex.Message);

                // The stack is identical every round of an outage: keep it
                // for the first failure, then only the message, and only
                // when something changed.
                _logger.Log(
                    quiet && reason == lastReason ? LogLevel.Trace : LogLevel.Warning,
                    KvmLogEvents.ReconnectAttemptFailed,
                    failedRounds == 1 ? ex : null,
                    "Legacy reconnector attempt {Attempt} for {Host} failed ({Reason}): {Error}",
                    failedRounds, _host, reason, ex.Message);
                lastReason = reason;

                var downFor = _time.GetElapsedTime(outageStartedAt);
                if (downFor >= nextSummary)
                {
                    _logger.LogWarning(
                        KvmLogEvents.ReconnectStillFailing,
                        "Legacy reconnector for {Host} still failing after {Attempt} round(s) over {DownForSeconds} s ({Reason}): {Error}",
                        _host, failedRounds, (long)downFor.TotalSeconds, reason, ex.Message);

                    // The next one at the next whole interval, so a sleep
                    // that skipped several does not log them back to back.
                    nextSummary = TimeSpan.FromTicks(
                        ((downFor.Ticks / StillFailingInterval.Ticks) + 1) * StillFailingInterval.Ticks);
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

            _logger.Log(
                quiet && failedRounds > 0 ? LogLevel.Trace : LogLevel.Information,
                KvmLogEvents.ReconnectBackoff,
                "Legacy reconnector for {Host} sleeping {DelayMs} ms before retry (attempt {Attempt} ended)",
                _host, (long)delay.TotalMilliseconds, failedRounds);
            _status?.BackingOff(delay);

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
                    woken = true;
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

    private static readonly TimeSpan DropPollInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Waits until the session is over and says how that was seen:
    /// <c>Session</c> when the peer ended it (its 1021 / 1022 line has the
    /// reason), <c>SocketPoll</c> when the socket was found closed first.
    /// </summary>
    internal static async Task<string> WaitForPeerDropAsync(
        Task sessionEnded, Func<bool> isTcpConnected, TimeSpan pollInterval, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var winner = await Task.WhenAny(
                sessionEnded,
                Task.Delay(pollInterval, ct)).ConfigureAwait(false);

            if (winner == sessionEnded)
            {
                return "Session";
            }

            if (!isTcpConnected())
            {
                // Kernel hasn't delivered FIN to the blocked read yet. Return
                // so the caller's finally disposes the peer; LegacyPeer's
                // teardown is bounded (it closes the socket to unblock a
                // wedged pump) and idempotent.
                return "SocketPoll";
            }
        }

        throw new OperationCanceledException(ct);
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

/// <summary>How a reconnect round logs its own lines during an outage (#16).</summary>
internal enum RoundVerbosity
{
    /// <summary>The first round after a session or at start: every line, stacks included.</summary>
    Full,

    /// <summary>The first round after a wake: every line at its usual level, no stacks.</summary>
    NoStacks,

    /// <summary>Any other round of an outage: Trace, no stacks; a changed Reason still logs its failure.</summary>
    Quiet,
}

/// <summary>How far the furthest attempt of a failed round got, from nowhere to a refused handshake.</summary>
internal enum LegacyConnectFailure
{
    /// <summary>Not one of the known stages, e.g. the session hook threw.</summary>
    Other,

    /// <summary>The host name did not resolve and no address had worked before.</summary>
    NameResolution,

    /// <summary>No route to the address (host or network unreachable, down).</summary>
    Unreachable,

    /// <summary>The TCP connect got no answer in time.</summary>
    Timeout,

    /// <summary>The host answered but nothing listens on the port.</summary>
    Refused,

    /// <summary>TCP connected but the MWB handshake failed (compat or security code).</summary>
    Handshake,
}

/// <summary>A reconnect round in which no candidate produced a session.</summary>
internal sealed class ReconnectRoundFailedException(LegacyConnectFailure reason, string message, Exception? inner)
    : Exception(message, inner)
{
    public LegacyConnectFailure Reason { get; } = reason;
}

/// <summary>
/// One port/compat pair the reconnector will probe in order. Use a list
/// of these to auto-detect which MWB variant a peer is actually running.
/// </summary>
public readonly record struct LegacyConnectionCandidate(int Port, MwbCompat Compat);

internal readonly record struct RoundWinner(LegacyPeer Peer, IPEndPoint Endpoint, MwbCompat Compat);
