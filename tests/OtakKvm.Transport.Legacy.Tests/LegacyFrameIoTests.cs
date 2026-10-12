using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Protocol;
using OtakKvm.Transport.Legacy.Wire;

namespace OtakKvm.Transport.Legacy.Tests;

public class LegacyFrameIoTests
{
    private const string Code = "1234567890ABCDEF";
    private static readonly uint Magic = MwbMagicNumber.Compute(Code);

    [Fact]
    public async Task WriterThenReader_RoundtripsSmallPacket()
    {
        var (writerSide, readerSide) = CreatePair();

        var writer = new LegacyFrameWriter(writerSide, Magic);
        var reader = new LegacyFrameReader(readerSide, Magic);

        var sent = new LegacyDATA
        {
            Type = LegacyPackageType.Mouse,
            Id = 42,
            Src = 0xAAAA1111u,
            Des = 0xBBBB2222u,
            Md = new MouseData { X = 100, Y = 200, WheelDelta = 0, DwFlags = 0x0200 },
        };

        await writer.WriteAsync(sent);
        var result = await reader.ReadAsync();

        result.Outcome.ShouldBe(FrameReadOutcome.Valid);
        result.Packet.Type.ShouldBe(LegacyPackageType.Mouse);
        result.Packet.Id.ShouldBe(42);
        result.Packet.Src.ShouldBe(0xAAAA1111u);
        result.Packet.Md.X.ShouldBe(100);
        result.Packet.Md.Y.ShouldBe(200);
    }

    [Fact]
    public async Task WriterThenReader_RoundtripsBigPacket()
    {
        var (writerSide, readerSide) = CreatePair();

        var writer = new LegacyFrameWriter(writerSide, Magic);
        var reader = new LegacyFrameReader(readerSide, Magic);

        var sent = new LegacyDATA
        {
            Type = LegacyPackageType.Handshake,
            Src = 0xDEADBEEF,
            Des = 0,
            Machine1 = 0x11111111,
            Machine2 = 0x22222222,
            Machine3 = 0x33333333,
            Machine4 = 0x44444444,
        };
        sent.WriteMachineName("peer-machine");

        await writer.WriteAsync(sent);
        var result = await reader.ReadAsync();

        result.Outcome.ShouldBe(FrameReadOutcome.Valid);
        result.Packet.Type.ShouldBe(LegacyPackageType.Handshake);
        result.Packet.Machine1.ShouldBe(0x11111111u);
        result.Packet.Machine2.ShouldBe(0x22222222u);
        result.Packet.Machine3.ShouldBe(0x33333333u);
        result.Packet.Machine4.ShouldBe(0x44444444u);
        result.Packet.ReadMachineName().ShouldBe("peer-machine");
    }

    [Fact]
    public async Task Reader_ReturnsInvalidMagic_WhenMagicMismatches()
    {
        var (writerSide, readerSide) = CreatePair();
        var writer = new LegacyFrameWriter(writerSide, Magic);
        var reader = new LegacyFrameReader(readerSide, Magic ^ 0x11110000u);

        await writer.WriteAsync(new LegacyDATA { Type = LegacyPackageType.Mouse });

        var result = await reader.ReadAsync();
        result.Outcome.ShouldBe(FrameReadOutcome.InvalidMagic);
    }

    [Fact]
    public async Task HeartbeatExL2_IsSmall_SoTheNextPacketStaysIntact()
    {
        // Observed with PowerToys: reading Heartbeat_ex_l2 as 64 bytes ate
        // the head of the clipboard chunk that followed it.
        var stream = new MemoryStream();
        var writer = new LegacyFrameWriter(stream, Magic);
        await writer.WriteAsync(new LegacyDATA { Type = LegacyPackageType.HeartbeatExL2, Id = 1 });
        var chunk = new LegacyDATA { Type = LegacyPackageType.ClipboardText, Id = 2, Src = 0x4F425A4Fu };
        chunk.WriteClipboardChunk([1, 2, 3]);
        await writer.WriteAsync(chunk);
        stream.Length.ShouldBe(LegacyDATA.SmallSize + LegacyDATA.BigSize);

        stream.Position = 0;
        var reader = new LegacyFrameReader(stream, Magic);
        (await reader.ReadAsync()).Packet.Type.ShouldBe(LegacyPackageType.HeartbeatExL2);
        var second = await reader.ReadAsync();
        second.Outcome.ShouldBe(FrameReadOutcome.Valid);
        second.Packet.Type.ShouldBe(LegacyPackageType.ClipboardText);
        second.Packet.Src.ShouldBe(0x4F425A4Fu);
    }

    [Fact]
    public async Task Reader_SkipsA64ByteSlotOnABadHead_LikeMwb()
    {
        // MWB treats a bad head as Invalid (0xFF, Matrix bit => big) and
        // consumes 64 bytes; the reader must stay aligned with that.
        var stream = new MemoryStream();
        await new LegacyFrameWriter(stream, Magic ^ 0x11110000u)
            .WriteAsync(new LegacyDATA { Type = LegacyPackageType.ClipboardText, Id = 1 });
        await new LegacyFrameWriter(stream, Magic)
            .WriteAsync(new LegacyDATA { Type = LegacyPackageType.Mouse, Id = 2 });

        stream.Position = 0;
        var reader = new LegacyFrameReader(stream, Magic);
        (await reader.ReadAsync()).Outcome.ShouldBe(FrameReadOutcome.InvalidMagic);
        var next = await reader.ReadAsync();
        next.Outcome.ShouldBe(FrameReadOutcome.Valid);
        next.Packet.Type.ShouldBe(LegacyPackageType.Mouse);
        next.Packet.Id.ShouldBe(2);
    }

    [Fact]
    public async Task Reader_ReturnsEndOfStream_WhenEmpty()
    {
        var pipe = new MemoryStream();
        pipe.Position = 0;

        var reader = new LegacyFrameReader(pipe, Magic);
        var result = await reader.ReadAsync();
        result.Outcome.ShouldBe(FrameReadOutcome.EndOfStream);
    }

    [Fact]
    public async Task Reader_ReturnsTruncated_WhenShort()
    {
        var pipe = new MemoryStream();
        pipe.Write(new byte[10]); // 10 bytes is less than the 32-byte header
        pipe.Position = 0;

        var reader = new LegacyFrameReader(pipe, Magic);
        var result = await reader.ReadAsync();
        result.Outcome.ShouldBe(FrameReadOutcome.TruncatedFrame);
    }

    [Fact]
    public async Task WriterAndReader_OverEncryptedStream_Work()
    {
        // Full stack: writer → CryptoStream → MemoryStream → CryptoStream → reader
        var pipe = new MemoryStream();
        using var sender = MwbCipher.FromSecurityCode(Code);
        using var receiver = MwbCipher.FromSecurityCode(Code);

        var writerSide = sender.CreateEncryptingStream(pipe);
        var writer = new LegacyFrameWriter(writerSide, Magic);

        var packet = new LegacyDATA
        {
            Type = LegacyPackageType.Mouse,
            Md = new MouseData { X = 1, Y = 2, WheelDelta = 0, DwFlags = 0x0200 },
        };
        await writer.WriteAsync(packet);
        writerSide.Flush();

        pipe.Position = 0;

        var readerSide = receiver.CreateDecryptingStream(pipe);
        var reader = new LegacyFrameReader(readerSide, Magic);

        var result = await reader.ReadAsync();
        result.Outcome.ShouldBe(FrameReadOutcome.Valid);
        result.Packet.Md.X.ShouldBe(1);
        result.Packet.Md.Y.ShouldBe(2);
    }

    [Fact]
    public async Task MultiplePacketsThroughSameStream_StayInSync()
    {
        var (writerSide, readerSide) = CreatePair();
        var writer = new LegacyFrameWriter(writerSide, Magic);
        var reader = new LegacyFrameReader(readerSide, Magic);

        await writer.WriteAsync(new LegacyDATA { Type = LegacyPackageType.Hello });
        await writer.WriteAsync(new LegacyDATA
        {
            Type = LegacyPackageType.Mouse,
            Md = new MouseData { X = 11, Y = 22 },
        });
        await writer.WriteAsync(new LegacyDATA
        {
            Type = LegacyPackageType.Keyboard,
            Kd = new KeybdData { WVk = 0x41 },
        });

        (await reader.ReadAsync()).Packet.Type.ShouldBe(LegacyPackageType.Hello);
        var mouse = await reader.ReadAsync();
        mouse.Packet.Type.ShouldBe(LegacyPackageType.Mouse);
        mouse.Packet.Md.X.ShouldBe(11);
        var kb = await reader.ReadAsync();
        kb.Packet.Type.ShouldBe(LegacyPackageType.Keyboard);
        kb.Packet.Kd.WVk.ShouldBe(0x41);
    }

    private static (Stream Writer, Stream Reader) CreatePair()
    {
        // Use the same MemoryStream for both ends so writes are visible on read.
        var stream = new MemoryStream();
        return (new NonClosingStreamFacade(stream), new NonClosingStreamFacade(stream));
    }

    private sealed class NonClosingStreamFacade(MemoryStream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            // Ensure we read from the beginning for the pair pattern
            var saved = inner.Position;
            if (saved == inner.Length)
            {
                inner.Position = 0;
            }

            return inner.Read(buffer, offset, count);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Position = inner.Length;
            inner.Write(buffer, offset, count);
        }
    }
}
