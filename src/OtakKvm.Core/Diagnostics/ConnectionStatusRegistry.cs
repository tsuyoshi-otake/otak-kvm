using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace OtakKvm.Core.Diagnostics;

/// <summary>Where an outbound link is in its connect cycle.</summary>
public enum LinkPhase
{
    /// <summary>Looking up the peer's address.</summary>
    Resolving,

    /// <summary>Dialling an address.</summary>
    Connecting,

    /// <summary>The transport is connected; the protocol handshake is running.</summary>
    Handshaking,

    /// <summary>A session is up.</summary>
    Up,

    /// <summary>The last attempt or session is over; waiting for the next attempt.</summary>
    Backoff,
}

/// <summary>Why an outbound link is not up: the furthest stage its last attempt reached, or the end of a session.</summary>
public enum LinkErrorKind
{
    /// <summary>Not one of the known stages, for example the session was refused on this side.</summary>
    Other,

    /// <summary>The host name did not resolve and no address had worked before.</summary>
    NameResolution,

    /// <summary>No route to the address (host or network unreachable or down).</summary>
    Unreachable,

    /// <summary>The connect got no answer in time.</summary>
    Timeout,

    /// <summary>The host answered but nothing listens on the port.</summary>
    Refused,

    /// <summary>
    /// The transport connected but the handshake failed: a wrong security
    /// code or protocol variant, or the peer refusing this host (its subnet
    /// check, for one). The peer does not say which.
    /// </summary>
    Handshake,

    /// <summary>An established session ended.</summary>
    Dropped,
}

/// <summary>The reason a link is not up, with the message of the failure that set it.</summary>
public sealed record LinkError(LinkErrorKind Kind, string Message);

/// <summary>One configured outbound link as <see cref="ConnectionStatusRegistry"/> reports it.</summary>
/// <param name="Target">The configured host (name or address) the link dials.</param>
/// <param name="Transport">The transport that dials it: <c>Legacy</c> (MWB TCP).</param>
/// <param name="Phase">Where the link is in its connect cycle.</param>
/// <param name="LastError">Why the link is not up; null while up and until the first attempt has ended.</param>
/// <param name="Since">
/// When the link entered its current condition: the connect time while up,
/// otherwise when it went down, or when it was registered if it has never
/// been up. "Down for 10 hours" is the time since this.
/// </param>
/// <param name="LastSuccess">When a session last came up; null if never.</param>
/// <param name="NextRetryAt">When the next attempt starts, while waiting in <see cref="LinkPhase.Backoff"/>.</param>
/// <param name="Attempts">Failed attempts since the link was last up.</param>
public sealed record LinkStatus(
    string Target,
    string Transport,
    LinkPhase Phase,
    LinkError? LastError,
    DateTimeOffset Since,
    DateTimeOffset? LastSuccess,
    DateTimeOffset? NextRetryAt,
    int Attempts)
{
    /// <summary>True while a session is up.</summary>
    public bool IsUp => Phase == LinkPhase.Up;
}

/// <summary>One listener as <see cref="ConnectionStatusRegistry"/> reports it.</summary>
/// <param name="Name"><c>Native</c>, <c>Legacy</c> or <c>LegacyClipboard</c>.</param>
/// <param name="Endpoint">The endpoint it listens on, or tried to.</param>
/// <param name="Up">True while it is listening.</param>
/// <param name="ErrorCode">
/// Winsock error of a failed start (10048 address in use, 10013 access
/// denied); null while listening or when the failure carried none.
/// </param>
/// <param name="Error">Message of a failed start; null while listening.</param>
public sealed record ListenerStatus(string Name, string Endpoint, bool Up, int? ErrorCode, string? Error);

/// <summary>
/// The writer side of one link's record in <see cref="ConnectionStatusRegistry"/>,
/// held by the component that dials the link. Calls follow its connect
/// cycle (resolve, connect, handshake, then up or failed, then back off) and
/// never throw.
/// </summary>
public interface ILinkStatusSink
{
    /// <summary>An attempt starts by looking up the peer's address.</summary>
    void Resolving();

    /// <summary>An address is being dialled.</summary>
    void Connecting();

    /// <summary>The transport connected; the handshake runs.</summary>
    void Handshaking();

    /// <summary>A session came up.</summary>
    void Connected();

    /// <summary>An attempt ended without a session, or the session was refused right after it came up.</summary>
    void Failed(LinkErrorKind kind, string message);

    /// <summary>An established session ended.</summary>
    void Dropped(string message);

    /// <summary>The next attempt starts after <paramref name="delay"/>.</summary>
    void BackingOff(TimeSpan delay);
}

/// <summary>
/// What the service knows about its connections, for the tray, <c>getState</c>
/// and the health log (#14): one record per configured outbound link, written
/// by its dialler through <see cref="ILinkStatusSink"/>, and one per listener.
/// Readers get immutable snapshots and never see the dialler's internals.
/// </summary>
/// <remarks>
/// Thread-safe. Times come from the injected <see cref="TimeProvider"/>
/// (wall clock, since they are shown to people). A record lives until its
/// dialler is removed (<see cref="Unregister"/>), at the latest as long as
/// the registry; it is built per service run, like the diallers.
/// </remarks>
public sealed class ConnectionStatusRegistry
{
    private readonly Lock _gate = new();
    private readonly List<LinkRecord> _links = [];
    private readonly List<ListenerStatus> _listeners = [];
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    public ConnectionStatusRegistry(TimeProvider? timeProvider = null, ILogger? logger = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Raised after a link came up or went down, after its error kind
    /// changed, and after a listener started or failed; not for every phase
    /// of a retry. Runs on the writer's thread outside the registry's lock.
    /// A handler that throws is logged and skipped, so it never reaches the
    /// writer's loop.
    /// </summary>
    public event Action? Changed;

    /// <summary>Every registered link, in registration order.</summary>
    public IReadOnlyList<LinkStatus> Links
    {
        get
        {
            lock (_gate)
            {
                return [.. _links.Select(l => l.Status)];
            }
        }
    }

    /// <summary>
    /// Every listener that started or failed to start, in the order first
    /// reported. One that is off by configuration or unsupported here is
    /// not listed.
    /// </summary>
    public IReadOnlyList<ListenerStatus> Listeners
    {
        get
        {
            lock (_gate)
            {
                return [.. _listeners];
            }
        }
    }

    /// <summary>Add a link that is not up yet; its dialler reports through the returned sink.</summary>
    public ILinkStatusSink Register(string target, string transport)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(transport);

        var record = new LinkRecord(
            this,
            new LinkStatus(target, transport, LinkPhase.Resolving, null, _time.GetUtcNow(), null, null, 0));
        lock (_gate)
        {
            _links.Add(record);
        }

        return record;
    }

    /// <summary>
    /// Remove the link <paramref name="sink"/> reports for (its dialler was
    /// stopped, e.g. the peer was unpaired). Later writes through the sink
    /// change nothing. Returns false when it was not registered here.
    /// </summary>
    public bool Unregister(ILinkStatusSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        bool removed;
        lock (_gate)
        {
            removed = sink is LinkRecord record && _links.Remove(record);
        }

        if (removed)
        {
            RaiseChanged();
        }

        return removed;
    }

    /// <summary>Record that listener <paramref name="name"/> is listening on <paramref name="endpoint"/>.</summary>
    public void ListenerStarted(string name, string endpoint) =>
        SetListener(new ListenerStatus(name, endpoint, true, null, null));

    /// <summary>Record that listener <paramref name="name"/> could not start.</summary>
    public void ListenerFailed(string name, string endpoint, int? errorCode, string error) =>
        SetListener(new ListenerStatus(name, endpoint, false, errorCode, error));

    private void SetListener(ListenerStatus status)
    {
        bool changed;
        lock (_gate)
        {
            var index = _listeners.FindIndex(l => l.Name == status.Name);
            changed = index < 0 || _listeners[index] != status;
            if (index < 0)
            {
                _listeners.Add(status);
            }
            else
            {
                _listeners[index] = status;
            }
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    private void Update(LinkRecord record, Func<LinkStatus, DateTimeOffset, LinkStatus> next)
    {
        bool changed;
        lock (_gate)
        {
            if (!_links.Contains(record))
            {
                // Unregistered: nobody reads it any more.
                return;
            }

            var before = record.Status;
            var after = next(before, _time.GetUtcNow());
            record.Status = after;
            changed = before.IsUp != after.IsUp || before.LastError?.Kind != after.LastError?.Kind;
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    private void RaiseChanged()
    {
        if (Changed is not { } handlers)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "A connection status subscriber failed");
            }
        }
    }

    private sealed class LinkRecord(ConnectionStatusRegistry registry, LinkStatus initial) : ILinkStatusSink
    {
        // Guarded by the registry's lock.
        public LinkStatus Status { get; set; } = initial;

        public void Resolving() => Enter(LinkPhase.Resolving);

        public void Connecting() => Enter(LinkPhase.Connecting);

        public void Handshaking() => Enter(LinkPhase.Handshaking);

        public void Connected() => registry.Update(this, (s, now) => s with
        {
            Phase = LinkPhase.Up,
            LastError = null,
            Since = s.IsUp ? s.Since : now,
            LastSuccess = now,
            NextRetryAt = null,
            Attempts = 0,
        });

        public void Failed(LinkErrorKind kind, string message) => registry.Update(this, (s, now) => s with
        {
            Phase = LinkPhase.Backoff,
            LastError = new LinkError(kind, message),
            Since = s.IsUp ? now : s.Since,
            NextRetryAt = null,
            Attempts = s.Attempts + 1,
        });

        public void Dropped(string message) => registry.Update(this, (s, now) => s with
        {
            Phase = LinkPhase.Backoff,
            LastError = new LinkError(LinkErrorKind.Dropped, message),
            Since = s.IsUp ? now : s.Since,
            NextRetryAt = null,
        });

        public void BackingOff(TimeSpan delay) => registry.Update(this, (s, now) => s with
        {
            Phase = LinkPhase.Backoff,
            NextRetryAt = now + delay,
        });

        // A new attempt while still marked up means the session ended
        // without a report; the link counts as down from now.
        private void Enter(LinkPhase phase) => registry.Update(this, (s, now) => s with
        {
            Phase = phase,
            Since = s.IsUp ? now : s.Since,
            NextRetryAt = null,
        });
    }
}
