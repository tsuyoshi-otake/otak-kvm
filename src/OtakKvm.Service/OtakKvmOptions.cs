namespace OtakKvm.Service;

/// <summary>
/// Runtime configuration for the otak-kvm service. Bound from the
/// <c>OtakKvm</c> section of <c>appsettings.json</c> or environment
/// variables (<c>OTAKKVM__*</c> with double underscores per the default
/// .NET configuration mapping).
/// </summary>
public sealed class OtakKvmOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "OtakKvm";

    /// <summary>
    /// MWB security code — shared secret that drives both the AES key
    /// derivation and the magic number. 16+ printable ASCII characters.
    /// When not set, the legacy listener is not started.
    /// </summary>
    public string? LegacySecurityCode { get; set; }

    /// <summary>TCP port for the MWB-compatible legacy listener.</summary>
    public int LegacyListenPort { get; set; } = 15101;

    /// <summary>UDP port for the native QUIC listener.</summary>
    public int NativeListenPort { get; set; } = 15201;

    /// <summary>
    /// Enable input capture (WH_MOUSE_LL / WH_KEYBOARD_LL). Off by default
    /// so a foreground dev run doesn't swallow the developer's keystrokes.
    /// </summary>
    public bool CaptureInput { get; set; }

    /// <summary>
    /// Advertise this host on <c>_otak-kvm._udp.local</c> via mDNS so
    /// native peers can auto-discover it.
    /// </summary>
    public bool AdvertiseMdns { get; set; } = true;

    /// <summary>
    /// Outbound legacy (MWB) peers to keep a connection to. Each entry is
    /// reconnected on failure with exponential backoff and woken on system
    /// resume (PowerModeChanged). Requires
    /// <see cref="LegacySecurityCode"/> to be set.
    /// </summary>
    public List<LegacyOutboundPeer> OutboundLegacyPeers { get; set; } = [];
}

/// <summary>
/// One outbound MWB-compatible peer to dial. The service will maintain a
/// persistent connection to this host using exponential-backoff retry.
/// </summary>
public sealed class LegacyOutboundPeer
{
    public required string Host { get; set; }
    public int Port { get; set; } = 15101;
}
