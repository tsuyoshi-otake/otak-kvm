using OtakKvm.Core;

namespace OtakKvm.Transport.Legacy.Clipboard;

/// <summary>
/// Turns the payload of an MWB image transfer, whichever way it came, into
/// the event the rest of otak-kvm works with.
/// </summary>
public static class LegacyClipboardImage
{
    /// <summary>
    /// The PNG at the start of <paramref name="payload"/>, or null and why
    /// not in <paramref name="failure"/>. MWB sends the whole buffer it
    /// encoded the PNG into, up to twice its size, so what follows the PNG is
    /// cut off. The event keeps a reference to <paramref name="payload"/>.
    /// </summary>
    /// <param name="sequence">The id of the MWB packet that brought or
    /// announced the image, which both connections of one machine carry; 0
    /// when there was none.</param>
    public static ClipboardImageEvent? TryCreate(
        ReadOnlyMemory<byte> payload,
        MachineId origin,
        MachineId target,
        long timestampUnixNs,
        long sequence,
        out MwbClipboardDecodeFailure failure)
    {
        if (ClipboardPng.Parse(payload.Span) is not { } layout)
        {
            failure = MwbClipboardDecodeFailure.InvalidPng;
            return null;
        }

        if (layout.Length > ClipboardPng.MaxBytes)
        {
            failure = MwbClipboardDecodeFailure.TooLarge;
            return null;
        }

        failure = MwbClipboardDecodeFailure.None;
        return new ClipboardImageEvent
        {
            Origin = origin,
            Target = target,
            TimestampUnixNs = timestampUnixNs,
            Sequence = sequence,
            MimeType = ClipboardPng.MimeType,
            Data = payload[..layout.Length],
        };
    }
}
