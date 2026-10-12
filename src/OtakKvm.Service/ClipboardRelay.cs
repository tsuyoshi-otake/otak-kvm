using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Ipc;

namespace OtakKvm.Service;

/// <summary>
/// Moves clipboard text between the peers and the user session. The Service
/// runs as LocalSystem in session 0 and cannot touch the user's clipboard,
/// so the tray App owns clipboard watch / read / write and talks to this
/// relay over IPC:
/// <list type="bullet">
/// <item>remote <see cref="ClipboardTextEvent"/> → IPC notification
/// <see cref="OtakKvm.Ipc.OtakKvmIpcConstants.ClipboardTextNotification"/> <c>{ text }</c> to the App;</item>
/// <item>IPC method <see cref="OtakKvm.Ipc.OtakKvmIpcConstants.PublishClipboardTextMethod"/> <c>{ text }</c> from the App →
/// broadcast <see cref="ClipboardTextEvent"/> to every peer.</item>
/// </list>
/// </summary>
/// <remarks>
/// Echo suppression (not re-sending text the App just applied from a peer)
/// is the App's job: only it sees which clipboard change it caused. The text
/// itself is never logged, only its length.
/// </remarks>
public sealed class ClipboardRelay
{
    /// <summary>
    /// Longest text shared, in UTF-16 chars. MWB sends at most 1 MiB of
    /// compressed text inline; larger data needs its pull path, which is
    /// not implemented, so larger text is refused up front.
    /// </summary>
    public const int MaxChars = 1_000_000;

    private readonly MachineId _selfId;
    private readonly bool _enabled;
    private readonly Func<InputEvent, CancellationToken, ValueTask> _dispatch;
    private readonly Func<string, object, Task> _notify;
    private readonly Func<bool> _hasUserSession;
    private readonly IOtakKvmClock _clock;
    private readonly ILogger _logger;

    /// <param name="selfId">This machine; stamped as the origin of published text.</param>
    /// <param name="enabled">MWB "Share clipboard"; false refuses both directions.</param>
    /// <param name="dispatch">Sends a locally originated event to the peers (the router).</param>
    /// <param name="notify">Pushes an IPC notification (method, params) to the App.</param>
    /// <param name="hasUserSession">True while at least one App is connected over IPC.</param>
    /// <param name="clock">Timestamps published events.</param>
    /// <param name="logger">Diagnostics; sizes only.</param>
    public ClipboardRelay(
        MachineId selfId,
        bool enabled,
        Func<InputEvent, CancellationToken, ValueTask> dispatch,
        Func<string, object, Task> notify,
        Func<bool> hasUserSession,
        IOtakKvmClock clock,
        ILogger? logger = null)
    {
        _selfId = selfId;
        _enabled = enabled;
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
        _notify = notify ?? throw new ArgumentNullException(nameof(notify));
        _hasUserSession = hasUserSession ?? throw new ArgumentNullException(nameof(hasUserSession));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Handle an event the router delivers to this machine. Returns true
    /// when it was clipboard text (consumed here, whether forwarded to the
    /// App or dropped); false means the caller should apply it as input.
    /// The App notification runs in the background so the router's read
    /// pump never waits on IPC.
    /// </summary>
    public bool TryDeliverRemote(InputEvent evt)
    {
        if (evt is not ClipboardTextEvent clip)
        {
            return false;
        }

        if (!_enabled)
        {
            LogDropped("Inbound", "Disabled", clip.Text.Length);
            return true;
        }

        if (clip.Text.Length > MaxChars)
        {
            LogDropped("Inbound", "TooLarge", clip.Text.Length);
            return true;
        }

        if (!_hasUserSession())
        {
            LogDropped("Inbound", "NoUserSession", clip.Text.Length);
            return true;
        }

        _ = NotifyAppAsync(clip);
        return true;
    }

    /// <summary>
    /// Broadcast local clipboard text from the App. Returns true when it
    /// was handed to the router, false when it was refused (sharing off or
    /// text over <see cref="MaxChars"/>).
    /// </summary>
    public async Task<bool> PublishLocalAsync(string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (!_enabled)
        {
            LogDropped("Outbound", "Disabled", text.Length);
            return false;
        }

        if (text.Length > MaxChars)
        {
            LogDropped("Outbound", "TooLarge", text.Length);
            return false;
        }

        var evt = new ClipboardTextEvent
        {
            Origin = _selfId,
            Target = MachineId.None,
            TimestampUnixNs = _clock.UnixNanosNow(),
            Text = text,
        };
        await _dispatch(evt, ct).ConfigureAwait(false);
        _logger.LogInformation(
            KvmLogEvents.ClipboardPublished,
            "Clipboard text published to peers ({Chars} chars)", text.Length);
        return true;
    }

    /// <summary>
    /// IPC handler for <see cref="OtakKvmIpcConstants.PublishClipboardTextMethod"/>:
    /// params <c>{ "text": string }</c>. A request without a text string is
    /// refused (false).
    /// </summary>
    public Task<bool> HandlePublishRequestAsync(JsonElement? parameters, CancellationToken ct) =>
        parameters is { ValueKind: JsonValueKind.Object } body
            && body.TryGetProperty("text", out var textProp)
            && textProp.ValueKind == JsonValueKind.String
            ? PublishLocalAsync(textProp.GetString()!, ct)
            : Task.FromResult(false);

    private async Task NotifyAppAsync(ClipboardTextEvent clip)
    {
        try
        {
            await _notify(OtakKvmIpcConstants.ClipboardTextNotification, new { text = clip.Text }).ConfigureAwait(false);
            _logger.LogInformation(
                KvmLogEvents.ClipboardReceived,
                "Clipboard text from {Origin} handed to the user session ({Chars} chars)",
                clip.Origin, clip.Text.Length);
        }
        catch (Exception ex)
        {
            // The exception text comes from the pipe write, not the content.
            _logger.LogWarning(
                KvmLogEvents.ClipboardDropped,
                ex,
                "Clipboard text not shared: {Direction} {Reason}, {Size} chars",
                "Inbound", "NoUserSession", clip.Text.Length);
        }
    }

    private void LogDropped(string direction, string reason, int chars) =>
        _logger.LogWarning(
            KvmLogEvents.ClipboardDropped,
            "Clipboard text not shared: {Direction} {Reason}, {Size} chars",
            direction, reason, chars);
}
