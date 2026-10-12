using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Legacy.Clipboard;

namespace OtakKvm.Service;

/// <summary>
/// Decides what happens to a complete transfer from the MWB
/// clipboard/file port (15100): files are saved by
/// <see cref="ReceivedFileStore"/> (<see cref="KvmLogEvents.ReceivedFile"/>),
/// text and images are not supported on this port yet and are dropped
/// (<see cref="KvmLogEvents.ClipboardDropped"/>). The logs carry the
/// outcome, the peer and the size, never the name, the path or the
/// content.
/// </summary>
internal sealed class ReceivedTransferHandler(ILogger logger, string downloadsDirectory)
{
    /// <summary>Handle one transfer. Never throws for a failed save; cancellation propagates.</summary>
    public async Task HandleAsync(LegacyClipboardTransfer transfer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        var bytes = transfer.Payload.Length;
        if (transfer.Header.FileName is not { } peerName)
        {
            logger.LogWarning(
                KvmLogEvents.ClipboardDropped,
                "Clipboard transfer not shared: {Direction} {Reason}, {Size} bytes",
                "Inbound", "Unsupported", bytes);
            return;
        }

        string? saved;
        try
        {
            saved = await ReceivedFileStore.SaveAsync(downloadsDirectory, peerName, transfer.Payload, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The exception names the path, which may hold the user's name
            // and the file name; only its type goes to the log.
            logger.LogWarning(
                KvmLogEvents.ReceivedFile,
                "Received file from {PeerId}: {Outcome}, {Bytes} bytes ({ExceptionType})",
                transfer.PeerId, "WriteFailed", bytes, ex.GetType().Name);
            return;
        }

        if (saved is null)
        {
            logger.LogWarning(
                KvmLogEvents.ReceivedFile,
                "Received file from {PeerId}: {Outcome}, {Bytes} bytes",
                transfer.PeerId, "UnsafeName", bytes);
            return;
        }

        logger.LogInformation(
            KvmLogEvents.ReceivedFile,
            "Received file from {PeerId}: {Outcome}, {Bytes} bytes",
            transfer.PeerId, "Saved", bytes);
    }
}
