using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace OtakKvm.Transport.Legacy.Session;

/// <summary>
/// Long-running reconnect loop for a single legacy peer. On construction
/// the loop connects to the given <paramref name="host"/>:<paramref name="port"/>,
/// invokes <paramref name="onConnected"/> with the established
/// <see cref="LegacyPeer"/>, and waits for the peer's read pump to
/// complete. On failure (connect-time or mid-session) the loop sleeps
/// with exponential backoff and retries. This is the <b>main reliability
/// win</b> over Microsoft Mouse Without Borders — MWB's reconnect bails
/// out after a handful of failures; we retry forever with graceful
/// backoff until the transport is cancelled.
/// </summary>
/// <remarks>
/// <para>
/// Backoff schedule (per-attempt delay): 1s, 2s, 4s, 8s, 16s, 30s-cap.
/// Reset to 0 on successful connect or
/// <see cref="NotifyNetworkResume"/>.
/// </para>
/// <para>
/// <see cref="NotifyNetworkResume"/> is meant to be wired up to
/// <c>Microsoft.Win32.SystemEvents.PowerModeChanged</c> on the Service
/// side — the reconnector itself stays cross-platform-neutral so the
/// test project can exercise it without Windows-only types.
/// </para>
/// </remarks>
public sealed class LegacyReconnector : IAsyncDisposable
{
    private static readonly TimeSpan[] BackoffLadder =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
        TimeSpan.FromSeconds(30),
    ];

    private readonly string _host;
    private readonly int _port;
    private readonly LegacyPeerContext _context;
    private readonly Func<LegacyPeer, CancellationToken, Task> _onConnected;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0);
    private Task? _loop;
    private int _attempt;

    public LegacyReconnector(
        string host,
        int port,
        LegacyPeerContext context,
        Func<LegacyPeer, CancellationToken, Task> onConnected,
        ILogger? logger = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _port = port;
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _onConnected = onConnected ?? throw new ArgumentNullException(nameof(onConnected));
        _logger = logger ?? NullLogger.Instance;
    }

    public void Start()
    {
        if (_loop is not null)
        {
            throw new InvalidOperationException("Reconnector is already running.");
        }

        _loop = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    /// <summary>
    /// Reset the backoff ladder to its first rung and wake the loop if it
    /// is currently sleeping. Intended to be called from a
    /// <c>PowerModeChanged</c> handler when the system resumes — MWB
    /// stays asleep for the full 60s retry window; we jump on the
    /// opportunity immediately.
    /// </summary>
    public void NotifyNetworkResume()
    {
        Interlocked.Exchange(ref _attempt, 0);
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled — fine.
        }
    }

    /// <summary>
    /// Exposed for tests: compute the backoff delay for a given attempt
    /// number (0-based). Attempts beyond the ladder cap at the final
    /// entry.
    /// </summary>
    public static TimeSpan BackoffFor(int attempt)
    {
        if (attempt < 0)
        {
            attempt = 0;
        }

        var idx = Math.Min(attempt, BackoffLadder.Length - 1);
        return BackoffLadder[idx];
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            LegacyPeer? peer = null;
            try
            {
                _logger.LogInformation(
                    "Legacy reconnector connecting to {Host}:{Port} (attempt {Attempt})",
                    _host, _port, _attempt);

                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(60));

                peer = await LegacyPeer.ConnectAsync(
                    _host, _port, _context, _logger, connectCts.Token).ConfigureAwait(false);

                Interlocked.Exchange(ref _attempt, 0);
                _logger.LogInformation(
                    "Legacy reconnector connected: peer {Id} '{Name}'",
                    peer.Id, peer.DisplayName);

                await _onConnected(peer, ct).ConfigureAwait(false);

                // Hand off to the peer's lifetime. The read pump's
                // finally-block completes the Incoming channel on a clean
                // FIN; but if the OS hangs the kernel read (heavy CPU
                // contention) we might never observe the FIN. Poll the
                // socket as a belt-and-braces drop detector.
                await WaitForPeerDropAsync(peer, ct).ConfigureAwait(false);
                _logger.LogInformation("Legacy reconnector: peer {Id} dropped", peer.Id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Legacy reconnector attempt {Attempt} failed", _attempt);
            }
            finally
            {
                if (peer is not null)
                {
                    await peer.DisposeAsync().ConfigureAwait(false);
                }
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            var delay = BackoffFor(_attempt);
            _attempt = Math.Min(_attempt + 1, BackoffLadder.Length - 1);

            _logger.LogInformation(
                "Legacy reconnector sleeping {Delay} before retry", delay);

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                // Wait EITHER for the backoff delay, OR for a resume
                // notification that cuts the wait short.
                var delayTask = Task.Delay(delay, delayCts.Token);
                var wakeTask = _wake.WaitAsync(delayCts.Token);
                var winner = await Task.WhenAny(delayTask, wakeTask).ConfigureAwait(false);
                delayCts.Cancel();

                if (winner == wakeTask)
                {
                    _logger.LogInformation(
                        "Legacy reconnector woken by NotifyNetworkResume");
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
                // Kernel hasn't delivered FIN to the blocked read yet. Force
                // the pumps to shut down so the loop can retry immediately.
                // Don't await DisposeAsync — under parallel-test CPU pressure
                // the peer's DisposeAsync itself can block on the hung read
                // pump. Fire-and-forget lets the outer loop proceed
                // immediately; dispose finishes in the background.
                _ = Task.Run(async () =>
                {
                    try { await peer.DisposeAsync().ConfigureAwait(false); }
                    catch { }
                });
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
