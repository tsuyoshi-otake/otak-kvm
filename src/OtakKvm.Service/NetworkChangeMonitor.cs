using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service;

/// <summary>What a network change notification said.</summary>
internal enum NetworkChangeKind
{
    /// <summary>An interface gained, lost or changed an address (DHCP, Wi-Fi roam, IPv6 zone).</summary>
    AddressChanged,

    /// <summary>The machine went from no usable network to one.</summary>
    Available,

    /// <summary>The machine lost its last usable network.</summary>
    Unavailable,
}

/// <summary>
/// Network change notifications as <see cref="NetworkChangeMonitor"/> needs
/// them, so the debounce can be tested without touching real adapters.
/// <see cref="Changed"/> may be raised on any thread.
/// </summary>
internal interface INetworkChangeSource : IDisposable
{
    event Action<NetworkChangeKind>? Changed;

    /// <summary>Whether any non-loopback interface is up right now.</summary>
    bool IsNetworkAvailable { get; }
}

/// <summary>
/// <see cref="NetworkChange.NetworkAddressChanged"/> and
/// <see cref="NetworkChange.NetworkAvailabilityChanged"/>, subscribed from
/// construction until <see cref="Dispose"/>.
/// </summary>
internal sealed class SystemNetworkChangeSource : INetworkChangeSource
{
    public SystemNetworkChangeSource()
    {
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
    }

    public event Action<NetworkChangeKind>? Changed;

    public bool IsNetworkAvailable
    {
        get
        {
            try
            {
                return NetworkInterface.GetIsNetworkAvailable();
            }
            catch (NetworkInformationException)
            {
                // Unknown counts as available: a wasted reconnect round is
                // cheaper than a skipped one.
                return true;
            }
        }
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
    }

    private void OnAddressChanged(object? sender, EventArgs e) =>
        Changed?.Invoke(NetworkChangeKind.AddressChanged);

    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) =>
        Changed?.Invoke(e.IsAvailable ? NetworkChangeKind.Available : NetworkChangeKind.Unavailable);
}

/// <summary>
/// Turns a burst of network change notifications into one
/// <see cref="KvmLogEvents.NetworkChanged"/> line and at most one wake of the
/// reconnectors, so a peer that went away with the network is redialled as
/// soon as the network settles instead of when its backoff (up to 30 s)
/// runs out.
/// </summary>
/// <remarks>
/// <para>A burst ends once no change arrived for the quiet period (1.5 s), or
/// at the latest the max delay (5 s) after its first change, so a flapping
/// adapter still wakes the reconnectors every few seconds rather than never.
/// Windows raises several address notifications for one Wi-Fi reconnect or
/// DHCP renewal; each burst costs one log line and one wake.</para>
/// <para>The wake is skipped while no network is available: a round that
/// cannot succeed would only reset the reconnectors' backoff. The wake
/// itself must be cheap and must not block; it runs on a timer thread, and
/// an exception from it is logged, never thrown.</para>
/// <para>The monitor owns <paramref name="source"/> and disposes it. A burst
/// still pending at <see cref="Dispose"/> is dropped.</para>
/// </remarks>
internal sealed class NetworkChangeMonitor : IDisposable
{
    internal static readonly TimeSpan DefaultQuietPeriod = TimeSpan.FromSeconds(1.5);
    internal static readonly TimeSpan DefaultMaxDelay = TimeSpan.FromSeconds(5);

    private readonly INetworkChangeSource _source;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Func<int> _wake;
    private readonly TimeSpan _quietPeriod;
    private readonly TimeSpan _maxDelay;
    private readonly ITimer _timer;
    private readonly Lock _gate = new();
    private readonly List<NetworkChangeKind> _kinds = [];
    private int _changes;
    private long _burstStartedAt;
    private long _lastChangeAt;
    private bool _disposed;

    /// <param name="source">The notifications; owned and disposed by the monitor.</param>
    /// <param name="time">Clock and timer.</param>
    /// <param name="logger">Receives <see cref="KvmLogEvents.NetworkChanged"/>.</param>
    /// <param name="wake">Wakes the reconnectors; returns how many it notified.</param>
    /// <param name="quietPeriod">Silence that ends a burst; <see cref="DefaultQuietPeriod"/> when null.</param>
    /// <param name="maxDelay">Longest a burst is held after its first change; <see cref="DefaultMaxDelay"/> when null.</param>
    public NetworkChangeMonitor(
        INetworkChangeSource source,
        TimeProvider time,
        ILogger logger,
        Func<int> wake,
        TimeSpan? quietPeriod = null,
        TimeSpan? maxDelay = null)
    {
        _source = source;
        _time = time;
        _logger = logger;
        _wake = wake;
        _quietPeriod = quietPeriod ?? DefaultQuietPeriod;
        _maxDelay = maxDelay ?? DefaultMaxDelay;
        _timer = time.CreateTimer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        source.Changed += OnChanged;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _source.Changed -= OnChanged;
        _timer.Dispose();
        _source.Dispose();
    }

    private void OnChanged(NetworkChangeKind kind)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _lastChangeAt = _time.GetTimestamp();
            if (_changes == 0)
            {
                _burstStartedAt = _lastChangeAt;
            }

            _changes++;
            if (!_kinds.Contains(kind))
            {
                _kinds.Add(kind);
            }

            var untilMax = _maxDelay - _time.GetElapsedTime(_burstStartedAt);
            var due = untilMax < _quietPeriod ? untilMax : _quietPeriod;
            _timer.Change(due < TimeSpan.Zero ? TimeSpan.Zero : due, Timeout.InfiniteTimeSpan);
        }
    }

    private void Flush()
    {
        int changes;
        string kinds;
        long spanMs;
        lock (_gate)
        {
            // A timer that was re-armed while this burst was being flushed
            // fires once more with nothing to report.
            if (_disposed || _changes == 0)
            {
                return;
            }

            changes = _changes;
            kinds = string.Join(",", _kinds);
            spanMs = (long)_time.GetElapsedTime(_burstStartedAt, _lastChangeAt).TotalMilliseconds;
            _changes = 0;
            _kinds.Clear();
        }

        var available = _source.IsNetworkAvailable;
        var notified = 0;
        Exception? failure = null;
        if (available)
        {
            try
            {
                notified = _wake();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }

        _logger.Log(
            failure is null ? LogLevel.Information : LogLevel.Warning,
            KvmLogEvents.NetworkChanged,
            failure,
            "Network changed ({Changes} change(s) within {SpanMs} ms: {Kinds}); network available {Available}, woke {Notified} reconnector(s)",
            changes, spanMs, kinds, available, notified);
    }
}
