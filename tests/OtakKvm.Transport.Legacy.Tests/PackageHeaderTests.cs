using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Transport.Legacy.Tests;

public class PackageHeaderTests
{
    [Fact]
    public void Stamp_InjectsMagicBytes()
    {
        Span<byte> buf = stackalloc byte[LegacyDATA.SmallSize];
        // Put something non-zero in the payload so the checksum is interesting.
        for (var i = 4; i < LegacyDATA.SmallSize; i++)
        {
            buf[i] = (byte)i;
        }

        PackageHeader.Stamp(buf, 0xABCD1234u);

        // magic[16:23] in bytes[2], magic[24:31] in bytes[3]
        buf[2].ShouldBe((byte)0xCD);
        buf[3].ShouldBe((byte)0xAB);
    }

    [Fact]
    public void Stamp_ChecksumSumsBytes2Through31()
    {
        Span<byte> buf = stackalloc byte[LegacyDATA.SmallSize];
        buf[0] = 0x7B; // PackageType.Mouse — not in checksum.
        for (var i = 4; i < LegacyDATA.SmallSize; i++)
        {
            buf[i] = 1;
        }

        PackageHeader.Stamp(buf, 0u); // magic 0 → bytes[2]=0, bytes[3]=0

        byte expected = 0;
        for (var i = 2; i < LegacyDATA.SmallSize; i++)
        {
            expected += buf[i];
        }

        // After Stamp, buf[1] == expected but expected was computed AFTER
        // magic was written; account for that by computing from final buffer.
        buf[1].ShouldBe(expected);
    }

    [Fact]
    public void Checksum_IsTheWrappingByteSum_ForAnyPacket_AndIgnoresWhatFollows()
    {
        // The vector sum (#81) must equal MWB's byte loop for every packet.
        var random = new Random(81);
        for (var round = 0; round < 2000; round++)
        {
            var packet = new byte[LegacyDATA.SmallSize + (round % 2 * 32)];
            random.NextBytes(packet);
            if (round == 0)
            {
                Array.Fill(packet, (byte)0xFF);
            }

            var magic = (uint)random.NextInt64(0, 1L << 32);
            PackageHeader.Stamp(packet, magic);

            byte expected = 0;
            for (var i = 2; i < LegacyDATA.SmallSize; i++)
            {
                expected += packet[i];
            }

            packet[1].ShouldBe(expected);
            PackageHeader.Validate(packet, magic).ShouldBeTrue();

            // One changed byte among those summed is noticed.
            packet[4 + (round % 28)] ^= 0x10;
            PackageHeader.Validate(packet, magic).ShouldBeFalse();
        }
    }

    [Fact]
    public void StampAndValidate_AreReciprocal()
    {
        const uint magic = 0x12345678u;
        Span<byte> buf = stackalloc byte[LegacyDATA.SmallSize];
        buf[0] = (byte)LegacyPackageType.Mouse;
        for (var i = 4; i < LegacyDATA.SmallSize; i++)
        {
            buf[i] = (byte)(i * 7);
        }

        PackageHeader.Stamp(buf, magic);
        PackageHeader.Validate(buf, magic).ShouldBeTrue();
    }

    [Fact]
    public void Validate_RejectsWrongMagic()
    {
        Span<byte> buf = stackalloc byte[LegacyDATA.SmallSize];
        PackageHeader.Stamp(buf, 0x12345678u);

        PackageHeader.Validate(buf, 0xAAAA0000u).ShouldBeFalse();
    }

    [Fact]
    public void Validate_RejectsWrongChecksum()
    {
        const uint magic = 0x12345678u;
        Span<byte> buf = stackalloc byte[LegacyDATA.SmallSize];
        PackageHeader.Stamp(buf, magic);

        // Flip a payload byte — the checksum is now wrong.
        buf[10] ^= 0xFF;

        PackageHeader.Validate(buf, magic).ShouldBeFalse();
    }

    [Fact]
    public void Validate_RejectsShortBuffer()
    {
        Span<byte> buf = stackalloc byte[10];
        PackageHeader.Validate(buf, 0x12345678u).ShouldBeFalse();
    }

    [Fact]
    public void Validate_OnlyUsesUpper16BitsOfMagic()
    {
        // MWB compares (MagicNumber & 0xFFFF0000) vs (bytes[3]<<24 | bytes[2]<<16).
        // Lower 16 bits of magic must not affect validation.
        Span<byte> buf = stackalloc byte[LegacyDATA.SmallSize];
        PackageHeader.Stamp(buf, 0xABCD1234u);

        PackageHeader.Validate(buf, 0xABCDFFFFu).ShouldBeTrue();
        PackageHeader.Validate(buf, 0xABCD0000u).ShouldBeTrue();
    }

    [Fact]
    public void Erase_ZeroesHeaderButKeepsType()
    {
        Span<byte> buf = stackalloc byte[LegacyDATA.SmallSize];
        buf[0] = (byte)LegacyPackageType.Mouse;
        buf[1] = 0xAA;
        buf[2] = 0xBB;
        buf[3] = 0xCC;

        PackageHeader.Erase(buf);

        buf[0].ShouldBe((byte)LegacyPackageType.Mouse);
        buf[1].ShouldBe((byte)0);
        buf[2].ShouldBe((byte)0);
        buf[3].ShouldBe((byte)0);
    }

    [Fact]
    public void Stamp_BigPacket_OnlyTouchesFirst32Bytes()
    {
        // Feed in a 64-byte buffer with a distinctive pattern in the
        // big-packet extension (offsets 32-63). Stamp should not modify those.
        Span<byte> buf = stackalloc byte[LegacyDATA.BigSize];
        for (var i = 32; i < LegacyDATA.BigSize; i++)
        {
            buf[i] = 0x77;
        }

        PackageHeader.Stamp(buf, 0xCAFEBABEu);

        for (var i = 32; i < LegacyDATA.BigSize; i++)
        {
            buf[i].ShouldBe((byte)0x77);
        }
    }
}
