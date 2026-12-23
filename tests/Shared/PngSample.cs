using System.Buffers.Binary;
using OtakKvm.Core;

namespace OtakKvm.TestSupport;

/// <summary>
/// PNG files of any length for the clipboard tests: real chunks around a
/// body that no decoder could read. Linked into every test project that
/// needs one.
/// </summary>
internal static class PngSample
{
    /// <summary>Signature, header, an empty body chunk and the end.</summary>
    public const int MinLength = 8 + 25 + 12 + 12;

    private const int BodyOffset = 8 + 25 + 8;

    /// <summary>A PNG of exactly <paramref name="length"/> bytes; <paramref name="seed"/> tells two apart.</summary>
    public static byte[] OfLength(int length = 200, byte seed = 1, uint width = 1, uint height = 1) =>
        Build(length, width, height, body => body.Fill(seed));

    /// <summary>Like <see cref="OfLength"/>, with a body that base64 writes as nothing but '+'.</summary>
    public static byte[] AllPlusInBase64(int length) =>
        Build(length, 1, 1, body =>
        {
            for (var i = 0; i < body.Length; i++)
            {
                // base64 takes three bytes at a time from the start of the file.
                body[i] = ((BodyOffset + i) % 3) switch { 0 => 0xFB, 1 => 0xEF, _ => 0xBE };
            }
        });

    public static ClipboardImageEvent Event(MachineId origin, byte[] png) => new()
    {
        Origin = origin,
        Target = MachineId.None,
        TimestampUnixNs = 1,
        MimeType = ClipboardPng.MimeType,
        Data = png,
    };

    private delegate void BodyWriter(Span<byte> body);

    private static byte[] Build(int length, uint width, uint height, BodyWriter fill)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, MinLength);
        var png = new byte[length];
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(png, 0);

        var header = Chunk(png, 8, "IHDR"u8, 13);
        BinaryPrimitives.WriteUInt32BigEndian(header, width);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], height);
        fill(Chunk(png, 33, "IDAT"u8, length - MinLength));
        Chunk(png, length - 12, "IEND"u8, 0);
        return png;
    }

    private static Span<byte> Chunk(byte[] png, int offset, ReadOnlySpan<byte> type, int bodyLength)
    {
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(offset), (uint)bodyLength);
        type.CopyTo(png.AsSpan(offset + 4));
        return png.AsSpan(offset + 8, bodyLength);
    }
}
