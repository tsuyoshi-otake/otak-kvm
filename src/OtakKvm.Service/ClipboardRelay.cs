using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Ipc;

namespace OtakKvm.Service;

/// <summary>
/// Moves clipboard text and images between the peers and the user session.
/// The Service runs as LocalSystem in session 0 and cannot touch the user's
/// clipboard, so the tray App owns clipboard watch / read / write and talks
/// to this relay over IPC:
/// <list type="bullet">
/// <item>remote <see cref="ClipboardTextEvent"/> → IPC notification
/// <see cref="OtakKvmIpcConstants.ClipboardTextNotification"/>, and
/// <see cref="ClipboardImageEvent"/> →
/// <see cref="OtakKvmIpcConstants.ClipboardImageNotification"/>, to the App;</item>
/// <item>IPC methods <see cref="OtakKvmIpcConstants.PublishClipboardTextMethod"/> and
/// <see cref="OtakKvmIpcConstants.PublishClipboardImageMethod"/> from the App →
/// broadcast of the same events to every peer.</item>
/// </list>
/// </summary>
/// <remarks>
/// Every image passes here, whatever transport brought it, so this is where
/// the limits of <see cref="ClipboardPng"/> are enforced in both directions.
/// Echo suppression (not re-sending what the App just applied from a peer)
/// is the App's job: only it sees which clipboard change it caused. The
/// content itself is never logged, only its size.
/// </remarks>
public sealed class ClipboardRelay
{
    /// <summary>
    /// Longest text shared, in UTF-16 chars. MWB sends at most 1 MiB of
    /// compressed text inline; larger data needs its pull path, which is
    /// not implemented, so larger text is refused up front.
    /// </summary>
    public const int MaxChars = OtakKvmIpcConstants.MaxClipboardTextChars;

    private const string NoPeer = "NoPeer";

    private readonly MachineId _selfId;
    private readonly bool _enabled;
    private readonly Func<InputEvent, CancellationToken, ValueTask> _dispatch;
    private readonly Func<string, object, Task> _notify;
    private readonly Func<bool> _hasUserSession;
    private readonly Func<bool> _hasPeer;
    private readonly IOtakKvmClock _clock;
    private readonly ILogger _logger;

    /// <param name="selfId">This machine; stamped as the origin of published content.</param>
    /// <param name="enabled">MWB "Share clipboard"; false refuses both directions.</param>
    /// <param name="dispatch">Sends a locally originated event to the peers (the router).</param>
    /// <param name="notify">Pushes an IPC notification (method, params) to the App.</param>
    /// <param name="hasUserSession">True while at least one App is connected over IPC.</param>
    /// <param name="hasPeer">True while at least one peer is connected.</param>
    /// <param name="clock">Timestamps published events.</param>
    /// <param name="logger">Diagnostics; sizes only.</param>
    public ClipboardRelay(
        MachineId selfId,
        bool enabled,
        Func<InputEvent, CancellationToken, ValueTask> dispatch,
        Func<string, object, Task> notify,
        Func<bool> hasUserSession,
        Func<bool> hasPeer,
        IOtakKvmClock clock,
        ILogger? logger = null)
    {
        _selfId = selfId;
        _enabled = enabled;
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
        _notify = notify ?? throw new ArgumentNullException(nameof(notify));
        _hasUserSession = hasUserSession ?? throw new ArgumentNullException(nameof(hasUserSession));
        _hasPeer = hasPeer ?? throw new ArgumentNullException(nameof(hasPeer));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Handle an event the router delivers to this machine. Returns true
    /// when it was clipboard content (consumed here, whether forwarded to the
    /// App or dropped); false means the caller should apply it as input.
    /// The App notification runs in the background so the router's read
    /// pump never waits on IPC.
    /// </summary>
    public bool TryDeliverRemote(InputEvent evt)
    {
        switch (evt)
        {
            case ClipboardTextEvent text:
                if (InboundRefusal(DefectOf(text.Text)) is { } textRefusal)
                {
                    LogTextDropped("Inbound", textRefusal, text.Text.Length);
                }
                else
                {
                    _ = NotifyTextAsync(text);
                }

                return true;
            case ClipboardImageEvent image:
                if (InboundRefusal(DefectOf(image)) is { } imageRefusal)
                {
                    LogImageDropped("Inbound", imageRefusal, image.Data.Length);
                }
                else
                {
                    _ = NotifyImageAsync(image);
                }

                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Broadcast local clipboard text from the App. Returns true when it
    /// was handed to the router, false when it was refused (sharing off, text
    /// over <see cref="MaxChars"/>, or no peer to send it to). The App takes
    /// true as "the peers have this text" and does not send it again.
    /// </summary>
    public async Task<bool> PublishLocalAsync(string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (OutboundRefusal(DefectOf(text)) is { } refusal)
        {
            LogTextDropped("Outbound", refusal, text.Length);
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
    /// Broadcast a local clipboard image from the App. Like the text
    /// overload; refused as well when it is not a PNG within the limits of
    /// <see cref="ClipboardPng"/>.
    /// </summary>
    public async Task<bool> PublishLocalAsync(ReadOnlyMemory<byte> png, CancellationToken ct)
    {
        var evt = new ClipboardImageEvent
        {
            Origin = _selfId,
            Target = MachineId.None,
            TimestampUnixNs = _clock.UnixNanosNow(),
            MimeType = ClipboardPng.MimeType,
            Data = png,
        };
        if (OutboundRefusal(DefectOf(evt)) is { } refusal)
        {
            LogImageDropped("Outbound", refusal, png.Length);
            return false;
        }

        await _dispatch(evt, ct).ConfigureAwait(false);
        _logger.LogInformation(
            KvmLogEvents.ClipboardPublished,
            "Clipboard image published to peers ({Bytes} bytes)", png.Length);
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

    /// <summary>
    /// IPC handler for <see cref="OtakKvmIpcConstants.PublishClipboardImageMethod"/>:
    /// params <c>{ "png": base64 }</c>. A request without one is refused (false).
    /// </summary>
    public Task<bool> HandlePublishImageRequestAsync(JsonElement? parameters, CancellationToken ct) =>
        parameters is { ValueKind: JsonValueKind.Object } body
            && body.TryGetProperty("png", out var pngProp)
            && pngProp.ValueKind == JsonValueKind.String
            && pngProp.TryGetBytesFromBase64(out var png)
            ? PublishLocalAsync(png, ct)
            : Task.FromResult(false);

    private static string? DefectOf(string text) => text.Length > MaxChars ? "TooLarge" : null;

    private static string? DefectOf(ClipboardImageEvent image)
    {
        if (image.MimeType != ClipboardPng.MimeType || ClipboardPng.Parse(image.Data.Span) is not { } layout)
        {
            return "Undecodable";
        }

        return image.Data.Length > ClipboardPng.MaxBytes || layout.Pixels > ClipboardPng.MaxPixels ? "TooLarge" : null;
    }

    private string? InboundRefusal(string? defect) =>
        !_enabled ? "Disabled" : defect ?? (_hasUserSession() ? null : "NoUserSession");

    private string? OutboundRefusal(string? defect) =>
        !_enabled ? "Disabled" : defect ?? (_hasPeer() ? null : NoPeer);

    private async Task NotifyTextAsync(ClipboardTextEvent clip)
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

    private async Task NotifyImageAsync(ClipboardImageEvent image)
    {
        try
        {
            await _notify(OtakKvmIpcConstants.ClipboardImageNotification, new { png = image.Data }).ConfigureAwait(false);
            _logger.LogInformation(
                KvmLogEvents.ClipboardReceived,
                "Clipboard image from {Origin} handed to the user session ({Bytes} bytes)",
                image.Origin, image.Data.Length);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                KvmLogEvents.ClipboardDropped,
                ex,
                "Clipboard image not shared: {Direction} {Reason}, {Size} bytes",
                "Inbound", "NoUserSession", image.Data.Length);
        }
    }

    private void LogTextDropped(string direction, string reason, int chars) =>
        _logger.Log(
            LevelOf(reason),
            KvmLogEvents.ClipboardDropped,
            "Clipboard text not shared: {Direction} {Reason}, {Size} chars",
            direction, reason, chars);

    private void LogImageDropped(string direction, string reason, int bytes) =>
        _logger.Log(
            LevelOf(reason),
            KvmLogEvents.ClipboardDropped,
            "Clipboard image not shared: {Direction} {Reason}, {Size} bytes",
            direction, reason, bytes);

    // Copying while no peer is connected is ordinary use.
    private static LogLevel LevelOf(string reason) => reason == NoPeer ? LogLevel.Information : LogLevel.Warning;
}
