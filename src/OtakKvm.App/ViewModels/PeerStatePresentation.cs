using System.Windows.Media;
using OtakKvm.Core;

namespace OtakKvm.App.ViewModels;

/// <summary>How alarming a status is; drives the colour of status dots and text.</summary>
public enum StatusSeverity
{
    Neutral,
    Ok,
    Pending,
    Warning,
    Error,
}

/// <summary>
/// The single mapping from the Service's peer state / kind strings
/// (<see cref="PeerSnapshot.State"/>, <see cref="PeerSnapshot.Kind"/>, the
/// names of <see cref="PeerState"/> and <see cref="PeerKind"/>) to what the
/// user sees. Every page and the tray use this so one state never shows two
/// different labels or colours.
/// </summary>
public static class PeerStatePresentation
{
    public static readonly SolidColorBrush OkBrush = Freeze(Color.FromRgb(0x5A, 0xC8, 0x6A));       // green
    public static readonly SolidColorBrush PendingBrush = Freeze(Color.FromRgb(0x4C, 0xA8, 0xE8));  // blue
    public static readonly SolidColorBrush WarningBrush = Freeze(Color.FromRgb(0xF2, 0xB6, 0x3C));  // amber
    public static readonly SolidColorBrush ErrorBrush = Freeze(Color.FromRgb(0xE8, 0x4A, 0x4A));    // red
    public static readonly SolidColorBrush NeutralBrush = Freeze(Color.FromRgb(0x9A, 0x9A, 0x9A));  // gray

    /// <summary>
    /// Japanese label and severity for a peer state name. Unknown names
    /// (a newer Service) are shown verbatim as <see cref="StatusSeverity.Neutral"/>.
    /// </summary>
    public static (string Label, StatusSeverity Severity) Describe(string? state) => state switch
    {
        nameof(PeerState.Discovered) => ("検出済み", StatusSeverity.Neutral),
        nameof(PeerState.Handshaking) => ("接続中…", StatusSeverity.Pending),
        nameof(PeerState.Connected) => ("接続済み", StatusSeverity.Ok),
        nameof(PeerState.Degraded) => ("不安定", StatusSeverity.Warning),
        nameof(PeerState.Lost) => ("切断（再接続中）", StatusSeverity.Error),
        null or "" => ("不明", StatusSeverity.Neutral),
        _ => (state, StatusSeverity.Neutral),
    };

    /// <summary>
    /// True while input events can flow to the peer: <see cref="PeerState.Connected"/>
    /// or <see cref="PeerState.Degraded"/> (still routed, UI warns).
    /// </summary>
    public static bool IsLinkUp(string? state) =>
        state is nameof(PeerState.Connected) or nameof(PeerState.Degraded);

    /// <summary>User-facing name of the protocol a peer speaks.</summary>
    public static string KindLabel(string? kind) => kind switch
    {
        nameof(PeerKind.Native) => "otak-kvm (QUIC)",
        nameof(PeerKind.Legacy) => "MWB 互換",
        null or "" => "不明",
        _ => kind,
    };

    public static SolidColorBrush BrushFor(StatusSeverity severity) => severity switch
    {
        StatusSeverity.Ok => OkBrush,
        StatusSeverity.Pending => PendingBrush,
        StatusSeverity.Warning => WarningBrush,
        StatusSeverity.Error => ErrorBrush,
        _ => NeutralBrush,
    };

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
