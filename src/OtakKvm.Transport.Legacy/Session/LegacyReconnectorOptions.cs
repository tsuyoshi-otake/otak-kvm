using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Transport.Legacy.Session;

/// <summary>
/// Optional knobs of a <see cref="LegacyReconnector"/>. The defaults are the
/// production behaviour; tests pin the clock and the jitter source. A record,
/// so a caller can add to options built elsewhere with <c>with</c>.
/// </summary>
public sealed record LegacyReconnectorOptions
{
    /// <summary>
    /// A session that stayed up at least this long counts as healthy and
    /// resets the backoff to its first rung. A peer that drops right after
    /// the handshake keeps climbing the ladder instead of being redialled
    /// every second.
    /// </summary>
    public TimeSpan HealthySession { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// After a resume notification wakes the loop it waits this long before
    /// dialling, and every further notification in that window joins the
    /// same early round. A burst (several network events, a hotkey held
    /// down) therefore buys one round, not one per call.
    /// </summary>
    public TimeSpan WakeCoalescingWindow { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Looks the host name up once per round; every candidate of the round
    /// dials the addresses it returned. Null uses
    /// <see cref="System.Net.Dns.GetHostAddressesAsync(string, CancellationToken)"/>.
    /// A host given as an IP literal is never looked up.
    /// </summary>
    public Func<string, CancellationToken, Task<System.Net.IPAddress[]>>? Resolver { get; init; }

    /// <summary>
    /// How long one lookup may take before the round falls back to the last
    /// address that worked. A failing LLMNR / mDNS lookup takes about 2.5 s,
    /// so this leaves room for a slow but working one.
    /// </summary>
    public TimeSpan ResolveTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The candidate that won before this reconnector existed (e.g. before a
    /// service restart). It leads the first round; one that is not among the
    /// constructor's candidates is ignored, so a stale record can never add
    /// a port or scheme the configuration does not offer.
    /// </summary>
    public LegacyConnectionCandidate? InitialWinner { get; init; }

    /// <summary>
    /// The address the last session ran on before this reconnector existed.
    /// Treated like one this reconnector found itself: it leads while the
    /// lookup still returns it and is the fallback when the lookup fails.
    /// </summary>
    public System.Net.IPAddress? InitialAddress { get; init; }

    /// <summary>
    /// Called on the loop thread after a handshake succeeds with a candidate
    /// or address other than the remembered one, so the caller can persist
    /// them. An exception is logged and does not affect the session.
    /// </summary>
    public Action<LegacyConnectionCandidate, System.Net.IPAddress>? WinnerChanged { get; init; }

    /// <summary>
    /// Where the loop reports each stage of its connect cycle (#14), so the
    /// tray and <c>getState</c> can say why the peer is not connected and
    /// since when. Called on the loop thread; null reports nothing.
    /// </summary>
    public ILinkStatusSink? Status { get; init; }

    /// <summary>Clock for the backoff sleeps and session durations.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Uniform [0, 1) source for the ±20 % backoff jitter; null uses <see cref="Random.Shared"/>.</summary>
    public Func<double>? Random { get; init; }
}
