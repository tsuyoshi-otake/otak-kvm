using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OtakKvm.Core;

namespace OtakKvm.Transport.Native.Codec;

/// <summary>
/// Serializes and deserializes <see cref="InputEvent"/> values for the
/// native (QUIC) transport. MVP uses a length-prefixed JSON envelope; this
/// lives behind the codec interface so we can switch to protobuf in M5-next
/// without touching callers.
/// </summary>
/// <remarks>
/// Wire format per event:
/// <code>
/// [uint32-LE length N] [N bytes of JSON envelope]
/// </code>
/// The envelope is: <c>{"type":"MouseMoveEvent","body":{...}}</c>, where
/// <c>body</c> is the straight JSON of the concrete record (derived types
/// are resolved by the <c>type</c> discriminator in a dictionary mapped to
/// <see cref="KnownTypes"/>).
/// </remarks>
public static class NativeEventCodec
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        // Skip null fields to keep envelopes compact for high-rate mouse moves.
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(), new MachineIdJsonConverter() },
    };

    /// <summary>
    /// Concrete <see cref="InputEvent"/> types we serialize. Adding a new
    /// event type requires appending it here <i>and</i> to
    /// <see cref="DeserializeBody"/>. This split (instead of reflection) is
    /// deliberate — it keeps the protocol stable and lets static analysis
    /// catch missing cases.
    /// </summary>
    public static readonly IReadOnlyList<Type> KnownTypes =
    [
        typeof(MouseMoveEvent),
        typeof(MouseButtonEvent),
        typeof(MouseWheelEvent),
        typeof(KeyEvent),
        typeof(ClipboardTextEvent),
        typeof(ClipboardImageEvent),
        typeof(ClipboardFilesEvent),
        typeof(PeerHelloEvent),
        typeof(PeerHeartbeatEvent),
        typeof(PeerGoodbyeEvent),
        typeof(MatrixUpdateEvent),
        typeof(PairingRequestEvent),
        typeof(PairingResponseEvent),
    ];

    /// <summary>
    /// Encode one event to a newly-allocated buffer including the 4-byte
    /// length prefix. Suitable for <c>QuicStream.WriteAsync</c>.
    /// </summary>
    public static byte[] Encode(InputEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        var envelope = new Envelope(evt.GetType().Name, JsonSerializer.SerializeToElement(evt, evt.GetType(), JsonOptions));
        var payload = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);

        var buf = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), (uint)payload.Length);
        payload.CopyTo(buf.AsSpan(4));
        return buf;
    }

    /// <summary>
    /// Read exactly one length-prefixed event from <paramref name="stream"/>.
    /// Returns <see langword="null"/> on clean end-of-stream (zero bytes for
    /// the length prefix).
    /// </summary>
    public static async ValueTask<InputEvent?> DecodeAsync(
        Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var lenBuf = new byte[4];
        var first = await stream.ReadAsync(lenBuf.AsMemory(0, 1), ct).ConfigureAwait(false);
        if (first == 0)
        {
            return null;
        }

        if (first < 4)
        {
            var rest = await ReadExactAsync(stream, lenBuf.AsMemory(first, 4 - first), ct).ConfigureAwait(false);
            if (rest != 4 - first)
            {
                throw new EndOfStreamException("Native envelope length prefix truncated.");
            }
        }

        var length = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
        if (length == 0 || length > 16 * 1024 * 1024)
        {
            throw new InvalidDataException($"Native envelope length {length} out of range.");
        }

        var rent = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            var read = await ReadExactAsync(stream, rent.AsMemory(0, (int)length), ct).ConfigureAwait(false);
            if (read != length)
            {
                throw new EndOfStreamException("Native envelope payload truncated.");
            }

            var env = JsonSerializer.Deserialize<Envelope>(rent.AsSpan(0, (int)length), JsonOptions);
            return DeserializeBody(env.Type, env.Body);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rent);
        }
    }

    private static async ValueTask<int> ReadExactAsync(
        Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer[total..], ct).ConfigureAwait(false);
            if (n == 0)
            {
                return total;
            }

            total += n;
        }

        return total;
    }

    private static InputEvent DeserializeBody(string type, JsonElement body) => type switch
    {
        nameof(MouseMoveEvent) => Deserialize<MouseMoveEvent>(body),
        nameof(MouseButtonEvent) => Deserialize<MouseButtonEvent>(body),
        nameof(MouseWheelEvent) => Deserialize<MouseWheelEvent>(body),
        nameof(KeyEvent) => Deserialize<KeyEvent>(body),
        nameof(ClipboardTextEvent) => Deserialize<ClipboardTextEvent>(body),
        nameof(ClipboardImageEvent) => Deserialize<ClipboardImageEvent>(body),
        nameof(ClipboardFilesEvent) => Deserialize<ClipboardFilesEvent>(body),
        nameof(PeerHelloEvent) => Deserialize<PeerHelloEvent>(body),
        nameof(PeerHeartbeatEvent) => Deserialize<PeerHeartbeatEvent>(body),
        nameof(PeerGoodbyeEvent) => Deserialize<PeerGoodbyeEvent>(body),
        nameof(MatrixUpdateEvent) => Deserialize<MatrixUpdateEvent>(body),
        nameof(PairingRequestEvent) => Deserialize<PairingRequestEvent>(body),
        nameof(PairingResponseEvent) => Deserialize<PairingResponseEvent>(body),
        _ => throw new NotSupportedException($"Unknown native envelope type: {type}"),
    };

    private static T Deserialize<T>(JsonElement body) where T : InputEvent =>
        body.Deserialize<T>(JsonOptions)
            ?? throw new InvalidDataException($"Envelope body for {typeof(T).Name} was null.");

    private readonly record struct Envelope(string Type, JsonElement Body);

    private sealed class MachineIdJsonConverter : JsonConverter<MachineId>
    {
        public override MachineId Read(
            ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            new(reader.GetUInt32());

        public override void Write(
            Utf8JsonWriter writer, MachineId value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value.Value);
    }
}
