using System.Diagnostics;
using System.IO;
using System.Net.Quic;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Transport.Native.Session;

/// <summary>
/// Keeps one paired native peer connected (#29): dials it, hands the
/// session over, waits for the session to end, and dials again after a
/// backoff (1 s doubling to 30 s, ±20 % jitter). A session that lasted
/// <see cref="NativeReconnectorOptions.HealthySession"/> or a
/// <see cref="NotifyNetworkResume"/> starts the ladder over. One connect is
/// in flight at a time.
/// </summary>
/// <remarks>
/// <para>Logs the reconnect events the legacy reconnector logs, with "Native
/// reconnector" templates and the dialled endpoint as Host, so the diag
/// analyzer groups both: 1010 round, 1013 connected, 1014 dropped, 1015
/// failed (Warning on the first failed round of an outage, after a wake and
/// when the Reason changes; Trace otherwise), 1016 backoff, 1017 woken,
/// 1018 stopped, 1019 dispose failed, 1035 every 10 minutes of an outage.</para>
/// <para>The connect delegate owns the transport details (certificate,
/// expected pin, liveness); a session the hand-over rejects throws back here
/// and counts as a failed round.</para>
/// </remarks>
public sealed class NativeReconnector : IAsyncDisposable
{
    private const double BackoffJitter = 0.2;

    private readonly string _host;
    private readonly Func<CancellationToken, Task<IPeer>> _connect;
    private readonly Func<IPeer, CancellationToken, Task> _onConnected;
    private readonly ILogger _logger;
    private readonly NativeReconnectorOptions _options;
    private readonly ExponentialBackoff _backoff;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private int _resumeRequested;
    private Task? _loop;

    /// <param name="host">The dialled endpoint as logged (Host property).</param>
    /// <param name="connect">Opens one authenticated session; throws when it cannot.</param>
    /// <param name="onConnected">Hands the session over; throws when it is rejected.</param>
    public NativeReconnector(
        string host,
        Func<CancellationToken, Task<IPeer>> connect,
        Func<IPeer, CancellationToken, Task> onConnected,
        ILogger? logger = null,
        NativeReconnectorOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        _host = host;
        _connect = connect ?? throw new ArgumentNullException(nameof(connect));
        _onConnected = onConnected ?? throw new ArgumentNullException(nameof(onConnected));
        _logger = logger ?? NullLogger.Instance;
        _options = options ?? new NativeReconnectorOptions();
        _backoff = new ExponentialBackoff(_options.InitialDelay, _options.MaxDelay, BackoffJitter, _options.Random);
    }

    /// <summary>The dialled endpoint, as logged.</summary>
    public string Host => _host;

    public void Start()
    {
        if (_loop is not null)
        {
            throw new InvalidOperationException("Reconnector is already running.");
        }

        _loop = Task.Run(() => RunSupervisedAsync(_cts.Token));
    }

    /// <summary>
    /// Start the backoff ladder over and wake the loop if it is sleeping (a
    /// resume, a settled network change, the reconnect hotkey). Calls that
    /// arrive together collapse into one early round. Safe from any thread,
    /// also after dispose.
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
            // A wake is already pending.
        }
        catch (ObjectDisposedException)
        {
            // The loop is gone.
        }
    }

    /// <summary>
    /// The stage a failed round reached, for the logs and the App: a pure
    /// function of the exception, since most QUIC failures cannot be produced
    /// on loopback on demand.
    /// </summary>
    internal static LinkErrorKind Classify(Exception ex) => ex switch
    {
        AuthenticationException => LinkErrorKind.Handshake,
        QuicException { QuicError: QuicError.ConnectionRefused } => LinkErrorKind.Refused,
        QuicException { QuicError: QuicError.ConnectionTimeout or QuicError.ConnectionIdle } => LinkErrorKind.Timeout,
        QuicException { QuicError: QuicError.ConnectionAborted or QuicError.TransportError } => LinkErrorKind.Handshake,
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => LinkErrorKind.Refused,
        SocketException { SocketErrorCode: SocketError.TimedOut } => LinkErrorKind.Timeout,
        SocketException { SocketErrorCode: SocketError.HostUnreachable or SocketError.NetworkUnreachable
            or SocketError.NetworkDown or SocketError.AddressNotAvailable or SocketError.HostDown } => LinkErrorKind.Unreachable,
        TimeoutException => LinkErrorKind.Timeout,
        InvalidDataException => LinkErrorKind.Handshake,
        _ => LinkErrorKind.Other,
    };

    private async Task RunSupervisedAsync(CancellationToken ct)
    {
        try
        {
            await RunLoopAsync(ct).ConfigureAwait(false);
            _logger.LogInformation(
                KvmLogEvents.ReconnectLoopStopped,
                "Native reconnector for {Host} stopped ({Reason})", _host, "Cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogError(
                KvmLogEvents.ReconnectLoopStopped,
                ex, "Native reconnector for {Host} stopped ({Reason})", _host, "Faulted");
            throw;
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        // Failed rounds since the last connect: the logs' Attempt. Loop-thread only.
        var failedRounds = 0;
        var woken = false;
        long outageStartedAt = 0;
        var nextSummary = _options.StillFailingInterval;
        LinkErrorKind? lastReason = null;
        while (!ct.IsCancellationRequested)
        {
            IPeer? peer = null;
            long? connectedAt = null;
            var roundStartedAt = Stopwatch.GetTimestamp();
            var quiet = failedRounds > 0 && !woken;
            woken = false;
            try
            {
                _logger.Log(
                    quiet ? LogLevel.Trace : LogLevel.Information,
                    KvmLogEvents.ReconnectAttemptStarted,
                    "Native reconnector connecting to {Host} (attempt {Attempt})",
                    _host, failedRounds + 1);
                _options.Status?.Connecting();

                peer = await _connect(ct).ConfigureAwait(false);
                connectedAt = Stopwatch.GetTimestamp();
                _logger.LogInformation(
                    KvmLogEvents.ReconnectConnected,
                    "Native reconnector connected to {Host} on attempt {Attempt}: peer {PeerId} '{Name}'",
                    _host, failedRounds + 1, peer.Id, peer.DisplayName);
                failedRounds = 0;
                _options.Status?.Connected();

                await _onConnected(peer, ct).ConfigureAwait(false);

                // The session's end completes Incoming: the peer closed it,
                // the idle timeout fired, or its pin was removed.
                await peer.Incoming.Completion.WaitAsync(ct).ConfigureAwait(false);
                _logger.LogInformation(
                    KvmLogEvents.ReconnectPeerDropped,
                    "Native reconnector: peer {PeerId} dropped (seen by {DetectedBy})", peer.Id, "Session");
                _options.Status?.Dropped("Session ended");
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // Stopping: whatever the round threw is the teardown, not a failure.
                return;
            }
            catch (Exception ex)
            {
                failedRounds++;
                if (failedRounds == 1)
                {
                    outageStartedAt = roundStartedAt;
                    nextSummary = _options.StillFailingInterval;
                }

                var reason = Classify(ex);
                _options.Status?.Failed(reason, ex.Message);
                _logger.Log(
                    quiet && reason == lastReason ? LogLevel.Trace : LogLevel.Warning,
                    KvmLogEvents.ReconnectAttemptFailed,
                    failedRounds == 1 ? ex : null,
                    "Native reconnector attempt {Attempt} for {Host} failed ({Reason}): {Error}",
                    failedRounds, _host, reason, ex.Message);
                lastReason = reason;

                var downFor = Stopwatch.GetElapsedTime(outageStartedAt);
                if (downFor >= nextSummary)
                {
                    _logger.LogWarning(
                        KvmLogEvents.ReconnectStillFailing,
                        "Native reconnector for {Host} still failing after {Attempt} round(s) over {DownForSeconds} s ({Reason}): {Error}",
                        _host, failedRounds, (long)downFor.TotalSeconds, reason, ex.Message);
                    nextSummary = TimeSpan.FromTicks(
                        ((downFor.Ticks / _options.StillFailingInterval.Ticks) + 1) * _options.StillFailingInterval.Ticks);
                }
            }
            finally
            {
                // A teardown failure must never end the loop.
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
                            ex, "Native reconnector: dispose of peer {PeerId} for {Host} failed", peer.Id, _host);
                    }
                }
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (connectedAt is { } since && Stopwatch.GetElapsedTime(since) >= _options.HealthySession)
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
                "Native reconnector for {Host} sleeping {DelayMs} ms before retry (attempt {Attempt} ended)",
                _host, (long)delay.TotalMilliseconds, failedRounds);
            _options.Status?.BackingOff(delay);

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                var delayTask = Task.Delay(delay, delayCts.Token);
                var wakeTask = _wake.WaitAsync(delayCts.Token);
                var winner = await Task.WhenAny(delayTask, wakeTask).ConfigureAwait(false);
                delayCts.Cancel();

                if (winner == wakeTask && wakeTask.IsCompletedSuccessfully)
                {
                    woken = true;
                    _logger.LogInformation(
                        KvmLogEvents.ReconnectWoken,
                        "Native reconnector for {Host} woken by NotifyNetworkResume", _host);

                    // The rest of a burst joins this round.
                    await Task.Delay(_options.WakeCoalescingWindow, ct).ConfigureAwait(false);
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
                // The other wait was cancelled; loop again.
            }
        }
    }

    /// <summary>Stops the loop, closing a live session, and waits for it to end.</summary>
    public async ValueTask DisposeAsync()
    {
        if (!_cts.IsCancellationRequested)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch
            {
                // Logged as 1018 Faulted by the supervisor.
            }
        }

        _cts.Dispose();
        _wake.Dispose();
    }
}
