using System.Buffers.Binary;

namespace OtakKvm.Core;

/// <summary>Where a PNG ends and how large its picture is.</summary>
/// <param name="Length">Bytes up to and including the final chunk.</param>
/// <param name="Pixels">Width times height, from the header.</param>
public readonly record struct PngLayout(int Length, long Pixels);

/// <summary>
/// The one format clipboard images are shared in, on every transport
/// (<see cref="ClipboardImageEvent"/>), and its limits. MWB sends PNG too.
/// </summary>
public static class ClipboardPng
{
    public const string MimeType = "image/png";

    /// <summary>
    /// Largest image shared. As base64 it is 13.4 MiB, which has to fit in
    /// one frame of the native transport (16 MiB, also in older versions)
    /// and in one line of the Service pipe.
    /// </summary>
    public const int MaxBytes = 10 * 1024 * 1024;

    /// <summary>
    /// Most pixels a shared image may have (256 MiB once decoded). A small
    /// PNG can announce a huge picture, so this is checked before decoding.
    /// </summary>
    public const long MaxPixels = 64L * 1024 * 1024;

    private const int ChunkOverhead = 12;   // length, type, CRC
    private const int HeaderChunkBytes = 13;

    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// Walks the chunks of <paramref name="data"/>. Null when it is not a
    /// complete PNG. Bytes after the final chunk are allowed and not counted:
    /// MWB pads what it sends with zeros. The picture itself is not decoded.
    /// </summary>
    public static PngLayout? Parse(ReadOnlySpan<byte> data)
    {
        if (!data.StartsWith(Signature))
        {
            return null;
        }

        long pixels = 0;
        var offset = Signature.Length;
        while (data.Length - offset >= ChunkOverhead)
        {
            var bodyLength = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
            var type = data.Slice(offset + 4, 4);
            if (bodyLength > data.Length - offset - ChunkOverhead)
            {
                return null;
            }

            if (offset == Signature.Length)
            {
                if (!type.SequenceEqual("IHDR"u8) || bodyLength != HeaderChunkBytes)
                {
                    return null;
                }

                pixels = (long)BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 8)..])
                    * BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 12)..]);
                if (pixels <= 0)
                {
                    return null;
                }
            }

            offset += ChunkOverhead + (int)bodyLength;
            if (type.SequenceEqual("IEND"u8))
            {
                return new PngLayout(offset, pixels);
            }
        }

        return null;
    }
}
