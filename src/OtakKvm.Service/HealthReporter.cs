using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service;

/// <summary>
/// Logs a <see cref="HealthSnapshot"/> every <c>interval</c> (EventId 9001),
/// the machine matrix when it changes (EventId 9007) and warns about
/// duplicate live sessions of one machine (EventId 9004).
/// Observes only: it reads counters and state and never touches routing,
/// switching or sessions.
/// </summary>
/// <remarks>
/// <para>A failing snapshot is logged (9002) and the loop carries on; it never
/// takes the service down. The first snapshot is written at <see cref="Start"/>
/// so later ones have a baseline for counter deltas.</para>
/// </remarks>
public sealed class HealthReporter : IAsyncDisposable
{
    private readonly Func<HealthSnapshot> _collect;
    private readonly Action? _beforeSnapshot;
    private readonly ILogger _logger;
    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _matrixGate = new();
    private Task? _loop;

    // The matrix the last 9007 line carried; guarded by _matrixGate.
    private MatrixSlotHealth[]? _loggedMatrix;

    /// <param name="collect">Reads the current state.</param>
    /// <param name="logger">Destination of the snapshot lines.</param>
    /// <param name="interval">Time between snapshots; must be positive.</param>
    /// <param name="beforeSnapshot">
    /// Runs before each collection, e.g. to flush rate-limited log summaries so
    /// the snapshot follows the lines that explain its counters.
    /// </param>
    public HealthReporter(
        Func<HealthSnapshot> collect,
        ILogger logger,
        TimeSpan interval,
        Action? beforeSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(collect);
        ArgumentNullException.ThrowIfNull(logger);
        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "Interval must be positive.");
        }

        _collect = collect;
        _logger = logger;
        _interval = interval;
        _beforeSnapshot = beforeSnapshot;
    }

    /// <summary>Write the first snapshot and start the periodic loop.</summary>
    public void Start()
    {
        if (_loop is not null)
        {
            throw new InvalidOperationException("HealthReporter is already started.");
        }

        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    /// <summary>
    /// Collect and log one snapshot now. Failures are logged, not thrown.
    /// </summary>
    public void Report()
    {
        try
        {
            _beforeSnapshot?.Invoke();
            var snapshot = _collect();
            Log(snapshot);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(KvmLogEvents.HealthSnapshotFailed, ex, "Health snapshot failed");
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        Report();
        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                Report();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped by DisposeAsync.
        }
    }

    private void Log(HealthSnapshot s)
    {
        LogMatrixIfChanged(s.Matrix);

        var c = s.Router;
        _logger.LogInformation(
            KvmLogEvents.HealthSnapshot,
            "Health: uptime={UptimeSeconds}s self={SelfId} active={ActiveMachine} peers={PeerCount} slots={OccupiedSlots} "
            + "routedIn={RoutedIn} routedLocal={RoutedLocal} routedOut={RoutedOut} echoDropped={EchoDropped} "
            + "unknownTargetDropped={UnknownTargetDropped} deliveredLocal={DeliveredLocal} deliveryFailures={DeliveryFailures} "
            + "sendFailures={SendFailures} stalledSkipped={StalledSkipped} switches={CommittedSwitches} refusedAttempts={RefusedSwitchAttempts} "
            + "peerList={@Peers} linksDown={LinksDown} links={@Links} pid={ProcessId} processStartedAt={ProcessStartedAt}",
            (long)s.Uptime.TotalSeconds,
            s.Self,
            s.ActiveMachine,
            s.Peers.Count,
            s.OccupiedSlots,
            c.RoutedIn,
            c.RoutedLocal,
            c.RoutedOut,
            c.EchoDropped,
            c.UnknownTargetDropped,
            c.DeliveredLocal,
            c.DeliveryFailures,
            c.SendFailures,
            c.StalledSkipped,
            s.CommittedSwitches,
            s.RefusedSwitchAttempts,
            s.Peers,
            s.LinksDown,
            s.Links,
            s.Process.Id,
            s.Process.StartedAt);

        foreach (var group in s.FindDuplicateSessions())
        {
            _logger.LogWarning(
                KvmLogEvents.DuplicatePeerSessions,
                "Machine '{Name}' has {SessionCount} live sessions under different ids; broadcast input may be delivered twice: {@Sessions}",
                group.Name,
                group.Sessions.Count,
                group.Sessions);
        }
    }

    /// <summary>
    /// The matrix rarely changes, so it is logged on the first snapshot and
    /// then only when it differs from the last one logged (#16); it used to
    /// ride on every 9001 line. The line comes before its 9001 so a script
    /// reading forward always has the matrix in effect.
    /// </summary>
    private void LogMatrixIfChanged(IReadOnlyList<MatrixSlotHealth> matrix)
    {
        // Held while logging so two racing reports cannot log their
        // matrices in the opposite order to the one they recorded.
        lock (_matrixGate)
        {
            if (_loggedMatrix is not null && _loggedMatrix.SequenceEqual(matrix))
            {
                return;
            }

            _loggedMatrix = [.. matrix];
            _logger.LogInformation(
                KvmLogEvents.MatrixLayout,
                "Matrix: {SlotCount} slot(s) {@Matrix}",
                _loggedMatrix.Length,
                _loggedMatrix);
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
            catch (OperationCanceledException)
            {
                // expected
            }
        }

        _cts.Dispose();
    }
}
