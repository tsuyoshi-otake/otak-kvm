using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;

namespace OtakKvm.Transport.Legacy.Server;

/// <summary>Limits for <see cref="InboundThrottle"/>.</summary>
/// <param name="MaxInProgress">Connections in setup (scheme detection and
/// handshake) at once, from every source together.</param>
/// <param name="MaxInProgressPerSource">Connections in setup at once from one source.</param>
/// <param name="FailuresBeforeCooldown">Failed setups from one source within
/// <paramref name="FailureWindow"/> that start its cooldown.</param>
/// <param name="FailureWindow">How long a failed setup counts.</param>
/// <param name="Cooldown">How long a source is refused once it reached
/// <paramref name="FailuresBeforeCooldown"/>.</param>
/// <param name="RejectLogInterval">At most one rejection line per source in this interval.</param>
/// <param name="MaxTrackedSources">Sources remembered at once; the one seen
/// longest ago is forgotten first.</param>
public sealed record InboundThrottleLimits(
    int MaxInProgress,
    int MaxInProgressPerSource,
    int FailuresBeforeCooldown,
    TimeSpan FailureWindow,
    TimeSpan Cooldown,
    TimeSpan RejectLogInterval,
    int MaxTrackedSources)
{
    /// <summary>
    /// An MWB pool has at most 4 machines, so 4 setups at once leave room
    /// for every legitimate peer; 2 per source cover a peer that reconnects
    /// while its previous attempt is still ending.
    /// </summary>
    public static InboundThrottleLimits Default { get; } = new(
        MaxInProgress: 4,
        MaxInProgressPerSource: 2,
        FailuresBeforeCooldown: 3,
        FailureWindow: TimeSpan.FromSeconds(30),
        Cooldown: TimeSpan.FromSeconds(30),
        RejectLogInterval: TimeSpan.FromSeconds(60),
        MaxTrackedSources: 1024);
}

/// <summary>
/// Admission for the MWB listeners before any work is spent on a client
/// (#33). Scheme detection can cost a PBKDF2-SHA512 run of 100,000
/// iterations per connection (every PowerToys since 0.101 salts it anew), so the
/// work a client can cause before it proves the shared key is bounded:
/// connections in setup are capped in all and per source, and a source
/// whose setups keep failing is refused for a cooldown. Rejection logs are
/// limited to one line per source and interval, with the number left out.
/// </summary>
/// <remarks>
/// A source is an IPv4 address, or the /64 prefix of a global IPv6 address
/// (one host can use any address of its /64). Link-local IPv6 addresses
/// all share fe80::/64, so they count by full address. Thread-safe.
/// </remarks>
public sealed class InboundThrottle
{
    private readonly object _gate = new();
    private readonly Dictionary<IPAddress, Source> _sources = new();
    private readonly InboundThrottleLimits _limits;
    private readonly TimeProvider _time;
    private int _inProgress;
    private long _refused;

    public InboundThrottle(InboundThrottleLimits? limits = null, TimeProvider? time = null)
    {
        _limits = limits ?? InboundThrottleLimits.Default;
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.MaxInProgress, 1, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.MaxInProgressPerSource, 1, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.FailuresBeforeCooldown, 1, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.MaxTrackedSources, 1, nameof(limits));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Connections refused by <see cref="TryAdmit"/> so far.</summary>
    public long Refused => Interlocked.Read(ref _refused);

    /// <summary>
    /// Admit a connection from <paramref name="address"/> into setup, or give
    /// the reason it is refused: <c>SourceCoolingDown</c> (too many failed
    /// setups lately), <c>SourceBusy</c> (the source already has its share
    /// in setup) or <c>ServerBusy</c> (the listener has its share in setup).
    /// The caller ends an admission with <see cref="InboundAdmission.Succeed"/>
    /// once the client proved the shared key, and disposes it in every case;
    /// an admission disposed without success counts as a failed setup.
    /// </summary>
    public bool TryAdmit(
        IPAddress address,
        [NotNullWhen(true)] out InboundAdmission? admission,
        [NotNullWhen(false)] out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(address);
        var key = SourceOf(address);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            var source = Track(key, now);
            refusal = source.CoolingDownUntil > now ? "SourceCoolingDown"
                : source.InProgress >= _limits.MaxInProgressPerSource ? "SourceBusy"
                : _inProgress >= _limits.MaxInProgress ? "ServerBusy"
                : null;
            if (refusal is not null)
            {
                Interlocked.Increment(ref _refused);
                admission = null;
                return false;
            }

            source.InProgress++;
            _inProgress++;
            admission = new InboundAdmission(this, key);
            return true;
        }
    }

    /// <summary>
    /// Whether a rejection of a client from <paramref name="address"/> is
    /// logged now. The first one is; further ones within
    /// <see cref="InboundThrottleLimits.RejectLogInterval"/> are not, and
    /// <paramref name="notLogged"/> gives how many were left out since the
    /// source's previous line.
    /// </summary>
    public bool ShouldLogRejection(IPAddress address, out int notLogged)
    {
        ArgumentNullException.ThrowIfNull(address);
        var key = SourceOf(address);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            var source = Track(key, now);
            if (source.LastLogged is { } last && now - last < _limits.RejectLogInterval)
            {
                source.NotLogged++;
                notLogged = 0;
                return false;
            }

            notLogged = source.NotLogged;
            source.NotLogged = 0;
            source.LastLogged = now;
            return true;
        }
    }

    /// <summary>The key a client's address counts under (see the remarks).</summary>
    internal static IPAddress SourceOf(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address;
        }

        var bytes = address.GetAddressBytes();
        if (!address.IsIPv6LinkLocal)
        {
            Array.Clear(bytes, 8, 8);
        }

        // Without the scope id: the same host on two interfaces is one source.
        return new IPAddress(bytes);
    }

    internal void End(IPAddress key, bool succeeded)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            _inProgress--;
            var source = Track(key, now);
            source.InProgress--;
            if (succeeded)
            {
                source.Failures = 0;
                return;
            }

            if (source.Failures == 0 || now - source.FirstFailure >= _limits.FailureWindow)
            {
                source.Failures = 0;
                source.FirstFailure = now;
            }

            source.Failures++;
            if (source.Failures >= _limits.FailuresBeforeCooldown)
            {
                source.CoolingDownUntil = now + _limits.Cooldown;
                source.Failures = 0;
            }
        }
    }

    // Caller holds _gate.
    private Source Track(IPAddress key, DateTimeOffset now)
    {
        if (!_sources.TryGetValue(key, out var source))
        {
            if (_sources.Count >= _limits.MaxTrackedSources)
            {
                ForgetLeastRecentlySeen();
            }

            source = new Source();
            _sources[key] = source;
        }

        source.LastSeen = now;
        return source;
    }

    // Caller holds _gate. A source with a connection in setup is kept, so its
    // count stays right; at most MaxInProgress of them exist.
    private void ForgetLeastRecentlySeen()
    {
        IPAddress? oldest = null;
        var oldestSeen = DateTimeOffset.MaxValue;
        foreach (var (key, source) in _sources)
        {
            if (source.InProgress == 0 && source.LastSeen < oldestSeen)
            {
                oldest = key;
                oldestSeen = source.LastSeen;
            }
        }

        if (oldest is not null)
        {
            _sources.Remove(oldest);
        }
    }

    private sealed class Source
    {
        public int InProgress;
        public int Failures;
        public DateTimeOffset FirstFailure;
        public DateTimeOffset CoolingDownUntil;
        public DateTimeOffset? LastLogged;
        public int NotLogged;
        public DateTimeOffset LastSeen;
    }
}

/// <summary>
/// A connection admitted by <see cref="InboundThrottle.TryAdmit"/>. Ends
/// once: with <see cref="Succeed"/>, or as a failed setup on <see cref="Dispose"/>.
/// </summary>
public sealed class InboundAdmission : IDisposable
{
    private readonly InboundThrottle _throttle;
    private readonly IPAddress _key;
    private int _ended;

    internal InboundAdmission(InboundThrottle throttle, IPAddress key)
    {
        _throttle = throttle;
        _key = key;
    }

    /// <summary>The client proved the shared key: frees its place and clears the source's failures.</summary>
    public void Succeed() => End(succeeded: true);

    public void Dispose() => End(succeeded: false);

    private void End(bool succeeded)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 0)
        {
            _throttle.End(_key, succeeded);
        }
    }
}
