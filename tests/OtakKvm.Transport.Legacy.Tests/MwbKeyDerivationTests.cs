using System.Text;
using OtakKvm.Transport.Legacy.Crypto;

namespace OtakKvm.Transport.Legacy.Tests;

public class MwbKeyDerivationTests
{
    private const string SampleCode = "1234567890ABCDEF";

    [Fact]
    public void DeriveKey_IsDeterministic()
    {
        var a = MwbKeyDerivation.DeriveKey(SampleCode);
        var b = MwbKeyDerivation.DeriveKey(SampleCode);
        a.ShouldBe(b);
    }

    [Fact]
    public void DeriveKey_ProducesExpectedLength()
    {
        MwbKeyDerivation.DeriveKey(SampleCode).Length.ShouldBe(32);
    }

    [Fact]
    public void DeriveKey_DiffersPerCode()
    {
        var a = MwbKeyDerivation.DeriveKey(SampleCode);
        var b = MwbKeyDerivation.DeriveKey(SampleCode + "x");
        a.ShouldNotBe(b);
    }

    [Fact]
    public void DeriveKey_ThrowsForEmptyCode()
    {
        Should.Throw<ArgumentException>(() => MwbKeyDerivation.DeriveKey(string.Empty));
    }

    [Fact]
    public void DeriveIV_ReturnsAsciiOfTruncatedSalt()
    {
        var iv = MwbKeyDerivation.DeriveIV();
        iv.Length.ShouldBe(16);

        // Should equal ASCII of the first 16 chars of "18446744073709551615".
        var expected = Encoding.ASCII.GetBytes("1844674407370955");
        iv.ShouldBe(expected);
    }

    [Fact]
    public void DeriveIV_IsDeterministic()
    {
        var a = MwbKeyDerivation.DeriveIV();
        var b = MwbKeyDerivation.DeriveIV();
        a.ShouldBe(b);
    }

    [Fact]
    public void Constants_LockedForInterop()
    {
        MwbKeyDerivation.InitialIV.ShouldBe("18446744073709551615");
        MwbKeyDerivation.AesKeySize.ShouldBe(32);
        MwbKeyDerivation.AesIvSize.ShouldBe(16);
        MwbKeyDerivation.MinimumCodeLength.ShouldBe(16);
    }
}
