using OtakKvm.Transport.Legacy.Crypto;

namespace OtakKvm.Transport.Legacy.Tests;

public class MwbMagicNumberTests
{
    [Fact]
    public void Compute_IsDeterministic()
    {
        var a = MwbMagicNumber.Compute("1234567890ABCDEF");
        var b = MwbMagicNumber.Compute("1234567890ABCDEF");
        a.ShouldBe(b);
    }

    [Fact]
    public void Compute_DiffersPerCode()
    {
        var a = MwbMagicNumber.Compute("1234567890ABCDEF");
        var b = MwbMagicNumber.Compute("FEDCBA0987654321");
        a.ShouldNotBe(b);
    }

    [Fact]
    public void Compute_Bit31IsAlwaysZero()
    {
        // MWB uses (h[0] << 23), so bit 31 (from the top byte of h[0])
        // cannot be set. This is a quirk we intentionally preserve.
        for (var i = 0; i < 20; i++)
        {
            var magic = MwbMagicNumber.Compute($"code-{i:D02}-xxxxxxxxxxx");
            (magic & 0x80000000u).ShouldBe(0u);
        }
    }

    [Fact]
    public void Compute_ThrowsForEmpty()
    {
        Should.Throw<ArgumentException>(() => MwbMagicNumber.Compute(string.Empty));
    }

    // Expected values computed with Python's hashlib, independently of this
    // code base: hash the 32-byte zero-padded low-byte code, hash the digest
    // 50,000 more times (SHA-512 for PowerToys, SHA-256 for Garage), then
    // (h[0] << 23) + (h[1] << 16) + (h[^1] << 8) + h[2].
    [Theory]
    [InlineData("otak-kvm-magic-test-0000", MwbCompat.PowerToys, 0x721DC3B9u)]
    [InlineData("otak-kvm-magic-test-0002", MwbCompat.PowerToys, 0x5272B053u)]
    [InlineData("otak-kvm-magic-test-0002", MwbCompat.PowerToysSalted, 0x5272B053u)]
    [InlineData("otak-kvm-magic-test-0001", MwbCompat.Garage, 0x40D10939u)]
    [InlineData("otak-kvm-magic-test-0000", MwbCompat.Garage, 0x402F5A0Fu)]
    public void Compute_MatchesIndependentKnownAnswers(string code, MwbCompat compat, uint expected)
    {
        MwbMagicNumber.Compute(code, compat).ShouldBe(expected);
    }

    // For these codes h[0] bit 0 and h[1] bit 7 are both set, so the two
    // terms overlap at bit 23 and the sum carries into bit 24. PowerToys
    // and MWB add; a bitwise OR yields the second value and every frame of
    // such a peer fails validation (observed on about 25% of codes).
    [Theory]
    [InlineData("otak-kvm-magic-test-0002", MwbCompat.PowerToys, 0x5272B053u, 0x51F2B053u)]
    [InlineData("otak-kvm-magic-test-0000", MwbCompat.Garage, 0x402F5A0Fu, 0x3FAF5A0Fu)]
    public void Compute_CarriesOutOfBit23(string code, MwbCompat compat, uint added, uint ored)
    {
        var magic = MwbMagicNumber.Compute(code, compat);
        magic.ShouldBe(added);
        magic.ShouldNotBe(ored);
    }

    [Fact]
    public void Compute_LongCodesAreTruncated()
    {
        // Anything after the first 32 chars is ignored (matches MWB).
        var a = MwbMagicNumber.Compute(new string('a', 32));
        var b = MwbMagicNumber.Compute(new string('a', 32) + "ignored-tail");
        a.ShouldBe(b);
    }
}
