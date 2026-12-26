using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Transport.Legacy.Clipboard;

namespace OtakKvm.Service;

/// <summary>
/// Decides what happens to a complete transfer from the MWB
/// clipboard/file port (15100): files are saved by
/// <see cref="ReceivedFileStore"/> into the signed-in user's folder that
/// <see cref="IReceivedFilesLocation"/> gives (<see cref="KvmLogEvents.ReceivedFile"/>),
/// a clipboard image goes to <c>deliverImage</c>, and text is not supported on
/// this port and is dropped (<see cref="KvmLogEvents.ClipboardDropped"/>).
/// The logs carry the outcome, the peer and the size, never the name, the
/// path or the content.
/// </summary>
/// <param name="deliverImage">Routes an image as coming from the machine that
/// sent it; false when that machine has no MWB session with this one.</param>
internal sealed class ReceivedTransferHandler(
    ILogger logger,
    IReceivedFilesLocation location,
    IOtakKvmClock clock,
    Func<ClipboardImageEvent, bool> deliverImage)
{
    /// <summary>
    /// Handle one transfer: true when the file was saved or the image shared.
    /// Never throws for a failed save; cancellation propagates.
    /// </summary>
    public async Task<bool> HandleAsync(LegacyClipboardTransfer transfer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        var bytes = transfer.Payload.Length;
        if (transfer.Header.FileName is not { } peerName)
        {
            if (RefusalOfClipboard(transfer) is { } refusal)
            {
                logger.LogWarning(
                    KvmLogEvents.ClipboardDropped,
                    "Clipboard transfer not shared: {Direction} {Reason}, {Size} bytes",
                    "Inbound", refusal, bytes);
                return false;
            }

            return true;
        }

        string? saved = null;
        bool hasUser;
        try
        {
            hasUser = await location.TryRunAsUserAsync(async directory =>
                saved = await ReceivedFileStore.SaveAsync(directory, peerName, transfer.Payload, ct).ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException or SecurityException)
        {
            // The message may name the path, which holds the user's name and
            // the file name; only the type and the error code go to the log.
            logger.LogWarning(
                KvmLogEvents.ReceivedFile,
                "Received file from {PeerId}: {Outcome}, {Bytes} bytes ({ExceptionType} 0x{ErrorCode:X8})",
                transfer.PeerId, "WriteFailed", bytes, ex.GetType().Name, ErrorCodeOf(ex));
            return false;
        }

        if (!hasUser)
        {
            logger.LogWarning(
                KvmLogEvents.ReceivedFile,
                "Received file from {PeerId}: {Outcome}, {Bytes} bytes",
                transfer.PeerId, "NoUserSession", bytes);
            return false;
        }

        if (saved is null)
        {
            logger.LogWarning(
                KvmLogEvents.ReceivedFile,
                "Received file from {PeerId}: {Outcome}, {Bytes} bytes",
                transfer.PeerId, "UnsafeName", bytes);
            return false;
        }

        logger.LogInformation(
            KvmLogEvents.ReceivedFile,
            "Received file from {PeerId}: {Outcome}, {Bytes} bytes",
            transfer.PeerId, "Saved", bytes);
        return true;
    }

    // Delivers an image; otherwise the reason why the transfer was not shared.
    private string? RefusalOfClipboard(LegacyClipboardTransfer transfer)
    {
        if (transfer.Header.Kind != LegacyClipboardKind.Image)
        {
            return "Unsupported";
        }

        var image = LegacyClipboardImage.TryCreate(
            transfer.Payload, transfer.PeerId, MachineId.None, clock.UnixNanosNow(), sequence: 0, out var failure);
        if (image is null)
        {
            return failure == MwbClipboardDecodeFailure.TooLarge ? "TooLarge" : "Undecodable";
        }

        return deliverImage(image) ? null : "UnknownPeer";
    }

    // An HRESULT for every failure. Win32Exception keeps its Win32 code in
    // NativeErrorCode (its HResult is always E_FAIL), so it is wrapped the
    // way HRESULT_FROM_WIN32 does.
    private static int ErrorCodeOf(Exception ex) =>
        ex is Win32Exception { NativeErrorCode: > 0 } win32
            ? unchecked((int)0x80070000) | (win32.NativeErrorCode & 0xFFFF)
            : ex.HResult;
}
