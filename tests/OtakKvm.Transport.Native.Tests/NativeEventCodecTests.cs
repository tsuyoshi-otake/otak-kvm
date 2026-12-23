using OtakKvm.Core;
using OtakKvm.TestSupport;
using OtakKvm.Transport.Native.Codec;
using OtakKvm.Transport.Native.Quic;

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
    public async Task MachineFocus_RoundTripsItsEntryPoint()
    {
        var focus = new MachineFocusEvent
        {
            Origin = new MachineId(1u), Target = new MachineId(2u), TimestampUnixNs = 3, EntryX = 65535, EntryY = 12000,
        };

        using var ms = new MemoryStream(NativeEventCodec.Encode(focus));

        (await NativeEventCodec.DecodeAsync(ms)).ShouldBe(focus);
    }

    // The decoder lists the types by hand; one left out is skipped by the
    // receiver, so the feature silently does nothing between two machines.
    [Fact]
    public async Task EveryEventType_IsKnownToTheDecoder()
    {
        var types = typeof(InputEvent).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(InputEvent)) && !t.IsAbstract)
            .ToArray();
        types.ShouldContain(typeof(MachineFocusEvent));

        foreach (var type in types)
        {
            // Without its required members a known type is malformed JSON.
            var payload = System.Text.Encoding.UTF8.GetBytes($$$"""{"type":"{{{type.Name}}}","body":{}}""");
            using var ms = new MemoryStream([.. BitConverter.GetBytes((uint)payload.Length), .. payload]);

            var failure = await Record.ExceptionAsync(async () => await NativeEventCodec.DecodeAsync(ms));

            failure.ShouldNotBeOfType<NotSupportedException>($"{type.Name} has no case in DeserializeBody");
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

    // #28: the SPAKE2 shares and confirmations survive the JSON envelope
    // byte for byte, and each frame of a 63-character host name stays
    // within the handshake frame limit.
    [Fact]
    public async Task PairingFrames_RoundTripTheirBytes_WithinTheHandshakeLimit()
    {
        var name = new string('N', 63);
        var share = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        var confirmation = Enumerable.Range(0, 32).Select(i => (byte)(255 - i)).ToArray();
        InputEvent[] frames =
        [
            new PairingRequestEvent
            {
                Origin = new MachineId(2u), Target = MachineId.None, TimestampUnixNs = 1,
                DisplayName = name, Share = share,
            },
            new PairingChallengeEvent
            {
                Origin = new MachineId(1u), Target = new MachineId(2u), TimestampUnixNs = 2,
                DisplayName = name, Share = share, Confirmation = confirmation,
            },
            new PairingConfirmEvent
            {
                Origin = new MachineId(2u), Target = new MachineId(1u), TimestampUnixNs = 3,
                Confirmation = confirmation,
            },
        ];

        using var ms = new MemoryStream();
        foreach (var frame in frames)
        {
            var bytes = NativeEventCodec.Encode(frame);
            (bytes.Length - 4).ShouldBeLessThanOrEqualTo(NativeQuicConstants.MaxHandshakeFrameBytes);
            ms.Write(bytes);
        }

        ms.Position = 0;
        var request = (await NativeEventCodec.DecodeAsync(ms)).ShouldBeOfType<PairingRequestEvent>();
        request.DisplayName.ShouldBe(name);
        request.Share.ShouldBe(share);
        var challenge = (await NativeEventCodec.DecodeAsync(ms)).ShouldBeOfType<PairingChallengeEvent>();
        challenge.Target.ShouldBe(new MachineId(2u));
        challenge.Share.ShouldBe(share);
        challenge.Confirmation.ShouldBe(confirmation);
        var confirm = (await NativeEventCodec.DecodeAsync(ms)).ShouldBeOfType<PairingConfirmEvent>();
        confirm.Confirmation.ShouldBe(confirmation);
        (await NativeEventCodec.DecodeAsync(ms)).ShouldBeNull();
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

    // #30: the length is checked before the payload is read, so a prefix
    // with nothing behind it is refused as too long, not as truncated.
    [Theory]
    [InlineData(4097u, 4096)]
    [InlineData((uint)NativeEventCodec.MaxFrameBytes + 1, NativeEventCodec.MaxFrameBytes)]
    [InlineData(uint.MaxValue, NativeEventCodec.MaxFrameBytes)]
    public async Task LengthOverTheLimit_IsRefusedBeforeThePayloadIsRead(uint length, int limit)
    {
        using var ms = new MemoryStream(LengthPrefix(length));

        var ex = await Should.ThrowAsync<InvalidDataException>(async () =>
            await NativeEventCodec.DecodeAsync(ms, limit, onUnknownType: null));

        ex.Message.ShouldContain($"limit {limit}");
    }

    // An envelope is never empty: a zero length prefix is malformed, not a
    // frame whose empty payload then fails as JSON.
    [Theory]
    [InlineData(4096)]
    [InlineData(NativeEventCodec.MaxFrameBytes)]
    public async Task ZeroLength_IsRefusedAsOutOfRange(int limit)
    {
        using var ms = new MemoryStream(LengthPrefix(0));

        var ex = await Should.ThrowAsync<InvalidDataException>(async () =>
            await NativeEventCodec.DecodeAsync(ms, limit, onUnknownType: null));

        ex.Message.ShouldContain($"length 0 out of range (limit {limit})");
    }

    [Fact]
    public async Task DefaultDecode_RefusesAFrameOverMaxFrameBytes()
    {
        using var ms = new MemoryStream(LengthPrefix((uint)NativeEventCodec.MaxFrameBytes + 1));

        await Should.ThrowAsync<InvalidDataException>(async () => await NativeEventCodec.DecodeAsync(ms));
    }

    [Fact]
    public async Task FrameAtTheLimit_IsRead()
    {
        var bytes = NativeEventCodec.Encode(Heartbeat(7u));
        using var ms = new MemoryStream(bytes);

        var decoded = await NativeEventCodec.DecodeAsync(ms, bytes.Length - 4, onUnknownType: null);

        decoded.ShouldBeOfType<PeerHeartbeatEvent>().Origin.Value.ShouldBe(7u);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(NativeEventCodec.MaxFrameBytes + 1)]
    public async Task LimitOutOfRange_Throws(int limit)
    {
        using var ms = new MemoryStream();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () =>
            await NativeEventCodec.DecodeAsync(ms, limit, onUnknownType: null));
    }

    [Fact]
    public async Task UnknownType_WithACallback_IsSkipped_AndTheNextEventIsReturned()
    {
        using var ms = new MemoryStream([.. RawFrame("""{"type":"FutureEvent","body":{"x":1}}"""), .. NativeEventCodec.Encode(Heartbeat(9u))]);
        var skipped = new List<string>();

        var decoded = await NativeEventCodec.DecodeAsync(ms, NativeEventCodec.MaxFrameBytes, skipped.Add);

        decoded.ShouldBeOfType<PeerHeartbeatEvent>().Origin.Value.ShouldBe(9u);
        skipped.ShouldBe(["FutureEvent"]);
    }

    [Fact]
    public async Task UnknownTypeAtTheEnd_WithACallback_IsACleanEnd()
    {
        using var ms = new MemoryStream(RawFrame("""{"type":"FutureEvent","body":{}}"""));
        var skipped = new List<string>();

        (await NativeEventCodec.DecodeAsync(ms, NativeEventCodec.MaxFrameBytes, skipped.Add)).ShouldBeNull();
        skipped.ShouldBe(["FutureEvent"]);
    }

    [Fact]
    public async Task UnknownType_WithoutACallback_Throws()
    {
        using var ms = new MemoryStream(RawFrame("""{"type":"FutureEvent","body":{}}"""));

        await Should.ThrowAsync<NotSupportedException>(async () => await NativeEventCodec.DecodeAsync(ms));
    }

    [Theory]
    [InlineData("""{"body":{}}""")]
    [InlineData("""{"type":null,"body":{}}""")]
    [InlineData("""{"type":"","body":{}}""")]
    public async Task EnvelopeWithoutAType_IsMalformed_EvenWithACallback(string json)
    {
        using var ms = new MemoryStream(RawFrame(json));
        var skipped = new List<string>();

        await Should.ThrowAsync<InvalidDataException>(async () =>
            await NativeEventCodec.DecodeAsync(ms, NativeEventCodec.MaxFrameBytes, skipped.Add));
        skipped.ShouldBeEmpty();
    }

    private static PeerHeartbeatEvent Heartbeat(uint origin) => new()
    {
        Origin = new MachineId(origin),
        Target = MachineId.None,
        TimestampUnixNs = 0,
    };

    private static byte[] LengthPrefix(uint length)
    {
        var prefix = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(prefix, length);
        return prefix;
    }

    private static byte[] RawFrame(string json)
    {
        var payload = System.Text.Encoding.UTF8.GetBytes(json);
        return [.. LengthPrefix((uint)payload.Length), .. payload];
    }

    // A frame over the limit ends the receiver's session, so the largest
    // image has to fit whatever its bytes are.
    [Fact]
    public async Task LargestClipboardImage_FitsOneFrame_WhateverItsBytes()
    {
        var png = PngSample.AllPlusInBase64(ClipboardPng.MaxBytes);
        Convert.ToBase64String(png).Count(c => c == '+').ShouldBeGreaterThan(ClipboardPng.MaxBytes);

        var frame = NativeEventCodec.Encode(PngSample.Event(new MachineId(1), png));

        (frame.Length - 4).ShouldBeLessThanOrEqualTo(NativeEventCodec.MaxFrameBytes);
        using var stream = new MemoryStream(frame);
        var image = (await NativeEventCodec.DecodeAsync(stream)).ShouldBeOfType<ClipboardImageEvent>();
        image.MimeType.ShouldBe(ClipboardPng.MimeType);
        image.Data.Span.SequenceEqual(png).ShouldBeTrue();
    }
}
