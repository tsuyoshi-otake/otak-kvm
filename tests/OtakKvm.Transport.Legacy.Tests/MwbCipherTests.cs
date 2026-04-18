using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Transport.Legacy.Tests;

public class MwbCipherTests
{
    private const string Code = "1234567890ABCDEF";

    [Fact]
    public void Constructor_RejectsWrongKeySize()
    {
        Should.Throw<ArgumentException>(() => new MwbCipher(new byte[31], new byte[16]));
    }

    [Fact]
    public void Constructor_RejectsWrongIvSize()
    {
        Should.Throw<ArgumentException>(() => new MwbCipher(new byte[32], new byte[15]));
    }

    [Fact]
    public void EncryptDecrypt_RoundtripsExactBlock()
    {
        using var sender = MwbCipher.FromSecurityCode(Code);
        using var receiver = MwbCipher.FromSecurityCode(Code);

        var plaintext = new byte[LegacyDATA.SmallSize];
        for (var i = 0; i < plaintext.Length; i++)
        {
            plaintext[i] = (byte)(i * 3);
        }

        using var pipe = new MemoryStream();

        using (var encStream = sender.CreateEncryptingStream(pipe))
        {
            encStream.Write(plaintext);
            encStream.FlushFinalBlock();
        }

        pipe.Position = 0;
        var received = new byte[plaintext.Length];
        using (var decStream = receiver.CreateDecryptingStream(pipe))
        {
            var read = decStream.Read(received, 0, received.Length);
            read.ShouldBe(plaintext.Length);
        }

        received.ShouldBe(plaintext);
    }

    [Fact]
    public void EncryptDecrypt_WithDifferentCodes_ProducesGarbage()
    {
        using var sender = MwbCipher.FromSecurityCode(Code);
        using var receiver = MwbCipher.FromSecurityCode(Code + "!!");

        var plaintext = new byte[LegacyDATA.SmallSize];
        using var pipe = new MemoryStream();
        using (var encStream = sender.CreateEncryptingStream(pipe))
        {
            encStream.Write(plaintext);
            encStream.FlushFinalBlock();
        }

        pipe.Position = 0;
        var received = new byte[plaintext.Length];
        using (var decStream = receiver.CreateDecryptingStream(pipe))
        {
            _ = decStream.Read(received, 0, received.Length);
        }

        received.ShouldNotBe(plaintext);
    }

    [Fact]
    public void EncryptDecrypt_TwoBlocksChainViaCbc()
    {
        // Two identical 16-byte blocks should encrypt to different ciphertext
        // blocks under CBC, proving the IV is chained (not reset per block).
        using var sender = MwbCipher.FromSecurityCode(Code);
        using var pipe = new MemoryStream();
        using (var encStream = sender.CreateEncryptingStream(pipe))
        {
            encStream.Write(new byte[16]);
            encStream.Write(new byte[16]);
            encStream.FlushFinalBlock();
        }

        var ciphertext = pipe.ToArray();
        ciphertext.Length.ShouldBeGreaterThanOrEqualTo(32);

        ciphertext[..16].ShouldNotBe(ciphertext[16..32]);
    }

    [Fact]
    public void EncryptDecrypt_MultiplePackets_InSingleStream()
    {
        // Simulate the long-lived connection pattern: encrypt three DATA
        // structs in a row, then decrypt them in order on the peer side.
        using var sender = MwbCipher.FromSecurityCode(Code);
        using var receiver = MwbCipher.FromSecurityCode(Code);

        var packets = new[]
        {
            BuildPacket(LegacyPackageType.Handshake, 1),
            BuildPacket(LegacyPackageType.Mouse, 2),
            BuildPacket(LegacyPackageType.Keyboard, 3),
        };

        using var pipe = new MemoryStream();
        using (var encStream = sender.CreateEncryptingStream(pipe))
        {
            foreach (var p in packets)
            {
                encStream.Write(p);
            }

            encStream.FlushFinalBlock();
        }

        pipe.Position = 0;
        using var decStream = receiver.CreateDecryptingStream(pipe);
        for (var i = 0; i < packets.Length; i++)
        {
            var buffer = new byte[packets[i].Length];
            var read = decStream.Read(buffer, 0, buffer.Length);
            read.ShouldBe(buffer.Length);
            buffer.ShouldBe(packets[i]);
        }
    }

    private static byte[] BuildPacket(LegacyPackageType type, int id)
    {
        var data = new LegacyDATA { Type = type, Id = id };
        var buf = new byte[data.WireSize];
        data.CopyTo(buf);
        return buf;
    }
}
