using System.Net;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

/// <summary>Colour of the tray icon.</summary>
internal enum TrayState
{
    /// <summary>Not checked yet, or no console session for the agent (grey).</summary>
    Disconnected,

    /// <summary>
    /// The Service answers but no peer can receive input, or the Service or
    /// its agent is starting or restarting (amber).
    /// </summary>
    Connecting,

    /// <summary>At least one peer's link is up (green).</summary>
    Connected,

    /// <summary>
    /// The Service is stopped or does not answer, its agent keeps failing, a
    /// configured link has been down for <see cref="TrayStatus.LinkGracePeriod"/>
    /// or longer, or a listener did not start (red).
    /// </summary>
    Error,
}

/// <summary>
/// One thing the tray reports in red (#14). <paramref name="Key"/> names the
/// link or listener, so a toast reports it once and not on every poll.
/// </summary>
internal sealed record TrayProblem(string Key, string Text);

/// <summary>
/// What the tray shows for one <see cref="ServiceStatusSnapshot"/>: icon
/// colour, tooltip, the peer up/down toast and the problem toast. Kept apart
/// from <see cref="TrayHost"/> so the wording and the state rules are testable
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

    /// <summary>
    /// A configured link down this long is a problem (red); a shorter outage
    /// is a reconnect in progress.
    /// </summary>
    internal static readonly TimeSpan LinkGracePeriod = TimeSpan.FromSeconds(60);

    private const int MaxToastLines = 3;

    // Room for the start of the first line ("otak-kvm") when the rest is long.
    private const int MinHeadLength = 8;

    // A long host name is cut so the reason and the time stay readable.
    private const int MaxSubjectLength = 40;

    /// <summary>
    /// Red while <see cref="ProblemsFor"/> reports anything. Otherwise green
    /// only while input can actually reach a peer; a peer that is listed but
    /// lost or still handshaking keeps the icon amber.
    /// </summary>
    public static TrayState StateFor(ServiceStatusSnapshot state, DateTimeOffset now) =>
        ProblemsFor(state, now).Count > 0
            ? TrayState.Error
            : state.Peers.Any(p => PeerStatePresentation.IsLinkUp(p.State))
                ? TrayState.Connected
                : TrayState.Connecting;

    /// <summary>
    /// Configured links that have been down for <see cref="LinkGracePeriod"/>
    /// or longer, each with the reason and for how long, then listeners that
    /// did not start. Empty for a Service that does not report them.
    /// </summary>
    public static IReadOnlyList<TrayProblem> ProblemsFor(ServiceStatusSnapshot state, DateTimeOffset now)
    {
        var problems = new List<TrayProblem>();
        foreach (var link in state.Links ?? [])
        {
            var down = now - link.Since;
            if (link.Phase == nameof(LinkPhase.Up) || down < LinkGracePeriod)
            {
                continue;
            }

            problems.Add(new TrayProblem(
                $"link:{link.Target}",
                $"{Shorten(link.Target)}: {ReasonFor(link.LastError)}（{DurationText(down)}）"));
        }

        foreach (var listener in state.Listeners ?? [])
        {
            if (listener.Up)
            {
                continue;
            }

            var reason = ListenerReason(listener.ErrorCode) is { } r ? $"（{r}）" : string.Empty;
            problems.Add(new TrayProblem(
                $"listener:{listener.Name}",
                $"{ListenerSubject(listener)}待ち受けに失敗{reason}"));
        }

        return problems;
    }

    public static string TooltipFor(ServiceStatusSnapshot state, DateTimeOffset now)
    {
        var linkUp = state.Peers.Count(p => PeerStatePresentation.IsLinkUp(p.State));
        var status = linkUp > 0
            ? $"{linkUp} 台の PC と接続中"
            : state.Peers.Count > 0
                ? "接続を待っています"
                : "接続している PC はありません";
        var lines = new List<string> { status };
        var problems = ProblemsFor(state, now);
        if (problems.Count > 0)
        {
            lines.Add(problems[0].Text);
            if (problems.Count > 1)
            {
                lines.Add($"ほか {problems.Count - 1} 件の問題があります");
            }
        }

        var body = string.Join("\n", lines);
        var profile = string.IsNullOrEmpty(state.ActiveProfile)
            ? string.Empty
            : $"（{state.ActiveProfile}）";
        var head = $"otak-kvm — {state.SelfName}{profile}";

        // The status and problem lines matter more than a long machine name.
        var room = Math.Max(MinHeadLength, MaxTooltipLength - body.Length - 1);
        if (head.Length > room)
        {
            head = head[..(room - 1)] + "…";
        }

        var tip = head + "\n" + body;
        return tip.Length <= MaxTooltipLength ? tip : tip[..(MaxTooltipLength - 1)] + "…";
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

        return Toast(lines, "件の変化があります");
    }

    /// <summary>
    /// Toast text for problems that <paramref name="previous"/> did not have,
    /// matched by <see cref="TrayProblem.Key"/>. Null when there are none or
    /// when there is no earlier observation; the icon and the tooltip already
    /// show a problem that was there from the start.
    /// </summary>
    public static string? DescribeNewProblems(
        IReadOnlyList<TrayProblem>? previous, IReadOnlyList<TrayProblem> current)
    {
        if (previous is null)
        {
            return null;
        }

        var known = previous.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        return Toast([.. current.Where(p => !known.Contains(p.Key)).Select(p => p.Text)], "件の問題があります");
    }

    /// <summary>"59 秒", "12 分", "10 時間", "3 日": whole units, rounded down.</summary>
    internal static string DurationText(TimeSpan duration) =>
        duration < TimeSpan.FromMinutes(1) ? $"{(int)duration.TotalSeconds} 秒"
        : duration < TimeSpan.FromHours(1) ? $"{(int)duration.TotalMinutes} 分"
        : duration < TimeSpan.FromDays(1) ? $"{(int)duration.TotalHours} 時間"
        : $"{(int)duration.TotalDays} 日";

    /// <summary>The reason a link is down; a kind this App does not know reads as a plain failure.</summary>
    internal static string ReasonFor(LinkErrorSnapshot? error) =>
        (error is not null && Enum.TryParse<LinkErrorKind>(error.Kind, out var kind) ? kind : LinkErrorKind.Other) switch
        {
            LinkErrorKind.NameResolution => "名前解決できません",
            LinkErrorKind.Unreachable => "到達できません",
            LinkErrorKind.Timeout => "応答がありません",
            LinkErrorKind.Refused => "接続を拒否されました",
            LinkErrorKind.Handshake => "認証または互換モードが合いません",
            LinkErrorKind.Dropped => "切断されました",
            _ => "接続できません",
        };

    private static string? ListenerReason(int? errorCode) => errorCode switch
    {
        null => null,
        10048 => "ポート使用中",
        10013 => "アクセス拒否",
        _ => $"エラー {errorCode}",
    };

    // "MWB 15101 番の", or "<name> の" when the endpoint does not parse.
    private static string ListenerSubject(ListenerSnapshot listener)
    {
        var name = listener.Name switch
        {
            "Native" => "QUIC",
            "Legacy" => "MWB",
            "LegacyClipboard" => "MWB クリップボード",
            _ => listener.Name,
        };
        return IPEndPoint.TryParse(listener.Endpoint, out var endpoint)
            ? $"{name} {endpoint.Port} 番の"
            : $"{name} の";
    }

    private static string? Toast(List<string> lines, string moreSuffix)
    {
        if (lines.Count == 0)
        {
            return null;
        }

        if (lines.Count > MaxToastLines)
        {
            var hidden = lines.Count - (MaxToastLines - 1);
            lines = [.. lines.Take(MaxToastLines - 1), $"ほか {hidden} {moreSuffix}"];
        }

        return string.Join("\n", lines);
    }

    private static string Shorten(string subject) =>
        subject.Length <= MaxSubjectLength ? subject : subject[..(MaxSubjectLength - 1)] + "…";

    private static string NameOf(PeerSnapshot peer) =>
        string.IsNullOrWhiteSpace(peer.Name) ? "名前のない PC" : peer.Name;
}
