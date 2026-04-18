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

    [Fact]
    public void Compute_LongCodesAreTruncated()
    {
        // Anything after the first 32 chars is ignored (matches MWB).
        var a = MwbMagicNumber.Compute(new string('a', 32));
        var b = MwbMagicNumber.Compute(new string('a', 32) + "ignored-tail");
        a.ShouldBe(b);
    }
}
