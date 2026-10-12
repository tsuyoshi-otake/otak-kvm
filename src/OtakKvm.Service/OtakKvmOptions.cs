using OtakKvm.Transport.Legacy.Crypto;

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

    /// <summary>
    /// Which MWB variant the peers are expected to speak.
    /// <see cref="MwbCompat.Garage"/> (SHA-1 PBKDF2) matches the standalone
    /// Microsoft Garage MWB 2.2.1.x and 1.x; <see cref="MwbCompat.PowerToys"/>
    /// (SHA-512, fixed salt) matches PowerToys v0.64–v0.100;
    /// <see cref="MwbCompat.PowerToysSalted"/> (per-connection salt, 100,000
    /// rounds) matches PowerToys v0.101+. The listeners accept all three
    /// whatever this says — it only sets which is tried first — and an
    /// outbound peer without its own <see cref="LegacyOutboundPeer.Compat"/>
    /// falls back to the other two after this one. Default Garage because
    /// that is the more widely deployed binary in the wild.
    /// </summary>
    public MwbCompat LegacyCompat { get; set; } = MwbCompat.Garage;

    /// <summary>
    /// Override the machine name broadcast to MWB peers. When null,
    /// <see cref="Environment.MachineName"/> is used. Set this to something
    /// distinct from the peer's host name when testing against an MWB
    /// instance running on the same Windows box — MWB otherwise sees the
    /// connection as coming from itself and closes.
    /// </summary>
    public string? SelfNameOverride { get; set; }

    /// <summary>TCP port for the MWB-compatible legacy listener.</summary>
    public int LegacyListenPort { get; set; } = 15101;

    /// <summary>TCP port for the MWB clipboard / file-transfer subconnection.</summary>
    public int LegacyClipboardPort { get; set; } = 15100;

    /// <summary>
    /// Seconds without any packet after which a legacy session is closed
    /// and redialled, even when the peer never heartbeats steadily; 0 (the
    /// default) is off. Only set it when every legacy peer sends something
    /// at least that often: MWB heartbeats only every 1 to 5 minutes, and
    /// not at all to a machine missing from its own matrix. Peers that
    /// heartbeat every few seconds (otak-kvm) are closed after 15 s of
    /// silence regardless, and a vanished host is found by TCP probes.
    /// </summary>
    public int LegacyMaxSilenceSeconds { get; set; }

    /// <summary>
    /// MWB "Share clipboard": exchange clipboard text with the peers through
    /// the tray app. False refuses both directions.
    /// </summary>
    public bool ShareClipboard { get; set; } = true;

    /// <summary>UDP port for the native QUIC listener.</summary>
    public int NativeListenPort { get; set; } = 15201;

    /// <summary>
    /// Enable input capture (WH_MOUSE_LL / WH_KEYBOARD_LL). Off by default
    /// so a foreground dev run doesn't swallow the developer's keystrokes.
    /// </summary>
    public bool CaptureInput { get; set; }

    /// <summary>
    /// MWB "Easy Mouse" behaviour. <see cref="EasyMouseMode.Enable"/> =
    /// screen-edge switches always allowed; <see cref="EasyMouseMode.Ctrl"/>
    /// = only while Ctrl is held; <see cref="EasyMouseMode.Disable"/> =
    /// require hotkey to switch.
    /// </summary>
    public OtakKvm.Input.State.EasyMouseMode EasyMouseMode { get; set; } = OtakKvm.Input.State.EasyMouseMode.Enable;

    /// <summary>
    /// MWB "Block mouse at screen corners" — hides the 3-pixel corner
    /// zones from edge detection so close/maximize buttons stay clickable.
    /// </summary>
    public bool BlockAtCorners { get; set; } = true;

    /// <summary>
    /// MWB "Move mouse relatively" — send <c>MOUSEEVENTF_MOVE</c> deltas
    /// instead of <c>MOUSEEVENTF_ABSOLUTE</c>. Useful when peer monitors
    /// have very different DPIs and the absolute mapping feels too fast
    /// on one side.
    /// </summary>
    public bool MoveMouseRelatively { get; set; }

    /// <summary>
    /// MWB "Wrap Mouse" — when the cursor walks past the rightmost
    /// matrix column, it re-enters from the leftmost column (and vice
    /// versa). Off = edges just stop.
    /// </summary>
    public bool WrapMouse { get; set; }

    /// <summary>
    /// MWB "Same subnet only" — refuse peers from outside the local
    /// subnet. Safe default for home/office networks where cross-VPN
    /// discovery is a misconfiguration. A peer passes when it shares the
    /// prefix (the address's prefix length) of an address on an Up
    /// interface; an IPv6 link-local peer only on the interface it
    /// arrived on. With no active interface every peer passes.
    /// </summary>
    public bool SameSubnetOnly { get; set; }

    /// <summary>
    /// MWB "Block Screen Saver on other machines" — while we're the
    /// active input owner, nudge idle peers with a no-op event every
    /// 30 seconds so their screensaver / auto-lock doesn't engage.
    /// </summary>
    public bool BlockScreenSaverOnOtherMachines { get; set; }

    /// <summary>
    /// MWB "Hide mouse at screen edge" — when a remote peer is the
    /// active input owner, hide our local cursor so no stale arrow
    /// bumps around the user's display.
    /// </summary>
    public bool HideCursorWhenRemote { get; set; } = true;

    /// <summary>
    /// Advertise this host on <c>_otak-kvm._udp.local</c> via mDNS so
    /// native peers can auto-discover it.
    /// </summary>
    public bool AdvertiseMdns { get; set; } = true;

    /// <summary>
    /// Outbound legacy (MWB) peers to keep a connection to. Each entry is
    /// reconnected on failure with exponential backoff and woken on system
    /// resume (PowerModeChanged) and once a network change settles
    /// (<see cref="NetworkChangeMonitor"/>). Requires
    /// <see cref="LegacySecurityCode"/> to be set.
    /// </summary>
    public List<LegacyOutboundPeer> OutboundLegacyPeers { get; set; } = [];

    /// <summary>
    /// MWB "IP Mappings" — manual <c>hostname → IP</c> overrides. Used
    /// when mDNS discovery is unavailable or the user wants to pin a
    /// name to a specific IP. Keys are machine names; values are IP
    /// addresses or hostnames.
    /// </summary>
    public Dictionary<string, string> IpMappings { get; set; } = [];

    /// <summary>
    /// Diagnostics log file and periodic health snapshot. Not part of a
    /// named profile; it always comes from appsettings / environment.
    /// </summary>
    public DiagnosticsOptions Diagnostics { get; set; } = new();
}

/// <summary>
/// One outbound MWB-compatible peer to dial. The service will maintain a
/// persistent connection to this host using exponential-backoff retry.
/// </summary>
public sealed class LegacyOutboundPeer
{
    public required string Host { get; set; }
    public int Port { get; set; } = 15101;

    /// <summary>
    /// Per-peer compat override. When null, <see cref="OtakKvmOptions.LegacyCompat"/>
    /// is tried first and the other variants after it; when set, only this
    /// variant is tried. Setting it (e.g. <see cref="MwbCompat.PowerToysSalted"/>
    /// for a PowerToys v0.101+ host) stops the dialler from ever offering
    /// that peer a weaker key derivation.
    /// </summary>
    public MwbCompat? Compat { get; set; }

    /// <summary>
    /// Per-peer security code override. When null, inherits
    /// <see cref="OtakKvmOptions.LegacySecurityCode"/>. Lets peers with
    /// different security keys coexist in a single profile.
    /// </summary>
    public string? SecurityCode { get; set; }

    /// <summary>
    /// Human-friendly label used in UI + logs. Optional.
    /// </summary>
    public string? DisplayName { get; set; }
}
