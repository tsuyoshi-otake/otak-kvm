using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

/// <summary>Colour of the tray icon.</summary>
internal enum TrayState
{
    /// <summary>Not checked yet (grey).</summary>
    Disconnected,

    /// <summary>The Service answers but no peer can receive input (amber).</summary>
    Connecting,

    /// <summary>At least one peer's link is up (green).</summary>
    Connected,

    /// <summary>The Service does not answer (red).</summary>
    Error,
}

/// <summary>
/// What the tray shows for one <see cref="ServiceStatusSnapshot"/>: icon
/// colour, tooltip and the peer up/down toast. Kept apart from
/// <see cref="TrayHost"/> so the wording and the state rules are testable
/// without a shell icon. Peer states go through
/// <see cref="PeerStatePresentation"/>, the same rule the pages use.
/// </summary>
internal static class TrayStatus
{
    /// <summary>The shell truncates notify-icon tooltips beyond this many characters.</summary>
    internal const int MaxTooltipLength = 127;

    public const string CheckingTooltip = "otak-kvm — サービスを確認しています…";
    public const string ServiceDownTooltip = "otak-kvm — サービスに接続できません";
    public const string NoResponseTooltip = "otak-kvm — サービスから応答がありません";

    private const int MaxToastLines = 3;

    /// <summary>
    /// Green only while input can actually reach a peer. A peer that is
    /// listed but lost or still handshaking keeps the icon amber.
    /// </summary>
    public static TrayState StateFor(ServiceStatusSnapshot state) =>
        state.Peers.Any(p => PeerStatePresentation.IsLinkUp(p.State))
            ? TrayState.Connected
            : TrayState.Connecting;

    public static string TooltipFor(ServiceStatusSnapshot state)
    {
        var linkUp = state.Peers.Count(p => PeerStatePresentation.IsLinkUp(p.State));
        var status = linkUp > 0
            ? $"{linkUp} 台の PC と接続中"
            : state.Peers.Count > 0
                ? "接続を待っています"
                : "接続している PC はありません";
        var profile = string.IsNullOrEmpty(state.ActiveProfile)
            ? string.Empty
            : $"（{state.ActiveProfile}）";
        var head = $"otak-kvm — {state.SelfName}{profile}";

        // The status line matters more than a long machine name.
        var room = MaxTooltipLength - status.Length - 1;
        if (head.Length > room)
        {
            head = head[..Math.Max(0, room - 1)] + "…";
        }

        return head + "\n" + status;
    }

    /// <summary>
    /// Toast text for peers whose link came up or went down since
    /// <paramref name="previous"/>, matched by peer id so one PC leaving
    /// while another joins is still reported. Null when nothing changed or
    /// when there is no earlier observation to compare with.
    /// </summary>
    public static string? DescribeChanges(
        IReadOnlyList<PeerSnapshot>? previous, IReadOnlyList<PeerSnapshot> current)
    {
        if (previous is null)
        {
            return null;
        }

        var wasUp = previous
            .Where(p => PeerStatePresentation.IsLinkUp(p.State))
            .DistinctBy(p => p.Id)   // one PC can be listed on both transports
            .ToDictionary(p => p.Id);
        var isUp = current
            .Where(p => PeerStatePresentation.IsLinkUp(p.State))
            .DistinctBy(p => p.Id)   // one PC can be listed on both transports
            .ToDictionary(p => p.Id);

        var lines = new List<string>();
        lines.AddRange(isUp.Values
            .Where(p => !wasUp.ContainsKey(p.Id))
            .Select(p => $"{NameOf(p)} と接続しました"));
        lines.AddRange(wasUp.Values
            .Where(p => !isUp.ContainsKey(p.Id))
            .Select(p => $"{NameOf(p)} との接続が切れました"));

        if (lines.Count == 0)
        {
            return null;
        }

        if (lines.Count > MaxToastLines)
        {
            var hidden = lines.Count - (MaxToastLines - 1);
            lines = [.. lines.Take(MaxToastLines - 1), $"ほか {hidden} 件の変化があります"];
        }

        return string.Join("\n", lines);
    }

    private static string NameOf(PeerSnapshot peer) =>
        string.IsNullOrWhiteSpace(peer.Name) ? "名前のない PC" : peer.Name;
}
