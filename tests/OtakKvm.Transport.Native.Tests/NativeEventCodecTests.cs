using OtakKvm.Core;
using OtakKvm.Transport.Native.Codec;

namespace OtakKvm.Transport.Native.Tests;

public class NativeEventCodecTests
{
    [Fact]
    public async Task MouseMove_RoundTripsThroughPipe()
    {
        var original = new MouseMoveEvent
        {
            Origin = new MachineId(0xDEADBEEFu),
            Target = MachineId.None,
            TimestampUnixNs = 123_456_789L,
            DeltaX = 0,
            DeltaY = 0,
            Absolute = true,
            VirtualX = 32768,
            VirtualY = 16384,
        };

        var bytes = NativeEventCodec.Encode(original);
        using var ms = new MemoryStream(bytes);
        var decoded = await NativeEventCodec.DecodeAsync(ms);
        decoded.ShouldBeOfType<MouseMoveEvent>();
        var m = (MouseMoveEvent)decoded;
        m.Origin.Value.ShouldBe(0xDEADBEEFu);
        m.VirtualX.ShouldBe(32768);
        m.VirtualY.ShouldBe(16384);
        m.Absolute.ShouldBeTrue();
    }

    [Fact]
    public async Task Keyboard_Clipboard_Heartbeat_AllRoundTrip()
    {
        InputEvent[] events =
        [
            new KeyEvent
            {
                Origin = new MachineId(1u),
                Target = MachineId.None,
                TimestampUnixNs = 1,
                VirtualKey = 0x41, ScanCode = 30,
                State = KeyState.Down, Extended = false,
            },
            new ClipboardTextEvent
            {
                Origin = new MachineId(2u), Target = MachineId.None,
                TimestampUnixNs = 2, Text = "hello 世界",
            },
            new PeerHeartbeatEvent
            {
                Origin = new MachineId(3u), Target = MachineId.None,
                TimestampUnixNs = 3,
            },
        ];

        using var ms = new MemoryStream();
        foreach (var evt in events)
        {
            var bytes = NativeEventCodec.Encode(evt);
            ms.Write(bytes);
        }

        ms.Position = 0;
        foreach (var expected in events)
        {
            var decoded = await NativeEventCodec.DecodeAsync(ms);
            decoded.ShouldNotBeNull();
            decoded.GetType().ShouldBe(expected.GetType());
            decoded.Origin.ShouldBe(expected.Origin);
            decoded.TimestampUnixNs.ShouldBe(expected.TimestampUnixNs);
        }
    }

    [Fact]
    public async Task Sequence_RoundTrips_AndDefaultsToZeroWhenAbsent()
    {
        var numbered = new KeyEvent
        {
            Origin = new MachineId(1u),
            Target = MachineId.None,
            TimestampUnixNs = 1,
            Sequence = 12345,
            VirtualKey = 0x41, ScanCode = 30,
            State = KeyState.Up,
        };
        using (var ms = new MemoryStream(NativeEventCodec.Encode(numbered)))
        {
            (await NativeEventCodec.DecodeAsync(ms))!.Sequence.ShouldBe(12345);
        }

        // A peer built before the field existed sends no "sequence".
        var json = """{"type":"KeyEvent","body":{"origin":1,"target":0,"timestampUnixNs":1,"virtualKey":65,"scanCode":30,"state":"Up"}}"""u8.ToArray();
        var framed = new byte[4 + json.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(framed, (uint)json.Length);
        json.CopyTo(framed, 4);
        using var old = new MemoryStream(framed);
        (await NativeEventCodec.DecodeAsync(old))!.Sequence.ShouldBe(0);
    }

    [Fact]
    public async Task EmptyStream_ReturnsNull()
    {
        using var ms = new MemoryStream();
        (await NativeEventCodec.DecodeAsync(ms)).ShouldBeNull();
    }

    [Fact]
    public async Task TruncatedPayload_Throws()
    {
        var bytes = NativeEventCodec.Encode(new PeerHeartbeatEvent
        {
            Origin = new MachineId(1u),
            Target = MachineId.None,
            TimestampUnixNs = 0,
        });
        using var ms = new MemoryStream(bytes, 0, bytes.Length - 2);
        await Should.ThrowAsync<EndOfStreamException>(async () => await NativeEventCodec.DecodeAsync(ms));
    }
}
