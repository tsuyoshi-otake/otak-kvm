using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Transport.Legacy.Clipboard;

/// <summary>
/// Moves the clipboard images of one session that are too large for the
/// control connection (<see cref="LegacyClipboardFraming.MaxInlineBytes"/>)
/// over the peer's clipboard port: pushes ours, and pulls the ones it
/// announces.
/// </summary>
/// <remarks>
/// A transfer never throws and never outlives <see cref="TransferTimeout"/>
/// or the session. Each one ends in a log line: 6007 for a push the peer took,
/// 6003 with the reason for everything else.
/// </remarks>
internal sealed class LegacyImageChannel(
    MachineId peerId,
    LegacyClipboardRoute? route,
    IOtakKvmClock clock,
    ILogger logger,
    CancellationToken sessionEnded)
{
    /// <summary>10 MiB at about 1.4 Mbit/s.</summary>
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromSeconds(60);

    private CancellationTokenSource? _pushSuperseded;
    private Task _push = Task.CompletedTask;

    private readonly record struct Failure(string Reason, Exception? Error = null);

    /// <summary>
    /// Sends <paramref name="png"/> in the background once a push still in
    /// progress has been cancelled. Called by the session's write pump only,
    /// like <see cref="CancelPush"/>.
    /// </summary>
    public void Push(ReadOnlyMemory<byte> png)
    {
        CancelPush();
        _pushSuperseded = new CancellationTokenSource();
        var superseded = _pushSuperseded.Token;
        var previous = _push;
        _push = Task.Run(() => PushAsync(previous, png, superseded));
    }

    /// <summary>Newer clipboard content goes to the peer: stop sending the image it replaces.</summary>
    public void CancelPush()
    {
        // Never disposed: without a timer or a wait handle there is nothing
        // to release, and the push may still be using the token.
        _ = _pushSuperseded?.CancelAsync();
        _pushSuperseded = null;
    }

    /// <summary>
    /// Asks the peer for the content it announced in packet
    /// <paramref name="announcement"/>. Null when it is not an image, or when
    /// it could not be fetched.
    /// </summary>
    public async Task<ClipboardImageEvent?> PullAsync(int announcement, CancellationToken superseded)
    {
        LegacyImagePull? pulled = null;
        var failure = await TransferAsync(
            async (client, port, ct) => pulled = await client.PullImageAsync(port, ct).ConfigureAwait(false),
            superseded).ConfigureAwait(false);
        if (failure is { } failed)
        {
            LogDropped("Inbound", failed, 0);
            return null;
        }

        var (header, payload) = pulled!;
        if (payload is null)
        {
            LogDropped("Inbound", new Failure(header.Kind == LegacyClipboardKind.Image ? "TooLarge" : "Unsupported"), header.DataSize);
            return null;
        }

        var image = LegacyClipboardImage.TryCreate(
            payload, peerId, MachineId.None, clock.UnixNanosNow(), announcement, out var reason);
        if (image is null)
        {
            LogDropped(
                "Inbound",
                new Failure(reason == MwbClipboardDecodeFailure.TooLarge ? "TooLarge" : "Undecodable"),
                payload.Length);
        }

        return image;
    }

    /// <summary>A pulled image that the session could not take any more.</summary>
    public void LogPulledTooLate(ClipboardImageEvent image) =>
        LogDropped("Inbound", new Failure("SessionEnded"), image.Data.Length);

    private async Task PushAsync(Task previous, ReadOnlyMemory<byte> png, CancellationToken superseded)
    {
        await previous.ConfigureAwait(false);
        var startedAt = Stopwatch.GetTimestamp();
        var failure = await TransferAsync(
            (client, port, ct) => client.SendAsync(port, LegacyClipboardHeader.ForImage(png.Length), png, ct),
            superseded).ConfigureAwait(false);
        if (failure is { } failed)
        {
            LogDropped("Outbound", failed, png.Length);
            return;
        }

        logger.LogInformation(
            KvmLogEvents.ClipboardTransferSent,
            "Sent a {Kind} transfer of {Bytes} bytes to {PeerId} in {ElapsedMs} ms",
            LegacyClipboardKind.Image, png.Length, peerId, (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
    }

    /// <summary>Null when <paramref name="transfer"/> succeeded, otherwise why it did not.</summary>
    private async Task<Failure?> TransferAsync(
        Func<LegacyClipboardChannelClient, IPEndPoint, CancellationToken, Task> transfer, CancellationToken superseded)
    {
        if (route is null)
        {
            return new Failure("PeerUnreachable");
        }

        using var ends = CancellationTokenSource.CreateLinkedTokenSource(sessionEnded, superseded);
        ends.CancelAfter(TransferTimeout);
        try
        {
            ends.Token.ThrowIfCancellationRequested();
            var client = new LegacyClipboardChannelClient(route.Context, logger);
            await transfer(client, route.EndPoint, ends.Token).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return sessionEnded.IsCancellationRequested ? new Failure("SessionEnded")
                : superseded.IsCancellationRequested ? new Failure("Superseded")
                : ends.IsCancellationRequested ? new Failure("TransferTimeout")
                : ex is LegacyTransferNotReceivedException ? new Failure("NotReceived", ex)
                : new Failure("PeerUnreachable", ex);
        }
    }

    // Copying a file on the MWB side, copying again before an image arrived
    // and a session ending are ordinary use.
    private void LogDropped(string direction, Failure failure, long bytes) =>
        logger.Log(
            failure.Reason is "Unsupported" or "Superseded" or "SessionEnded" ? LogLevel.Information : LogLevel.Warning,
            KvmLogEvents.ClipboardDropped,
            failure.Error,
            "Clipboard image not shared with peer {PeerId}: {Direction} {Reason}, {Size} bytes",
            peerId, direction, failure.Reason, bytes);
}
