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
    public void DeriveSaltedKey_MatchesIndependentPbkdf2()
    {
        // Python: hashlib.pbkdf2_hmac('sha512', 'otak-kvm-test-code-0001'.encode('utf-8'),
        //                             bytes(range(16)), 100000, 32)
        var salt = Enumerable.Range(0, MwbKeyDerivation.SaltSize).Select(i => (byte)i).ToArray();

        var key = MwbKeyDerivation.DeriveSaltedKey("otak-kvm-test-code-0001", salt);

        Convert.ToHexStringLower(key).ShouldBe("32f6478938199e517b50b7478f8fa3a41d7e21a2d861e509edb11f4d11abba60");
    }

    [Fact]
    public void DeriveSaltedKey_DiffersPerSalt()
    {
        var saltA = new byte[MwbKeyDerivation.SaltSize];
        var saltB = new byte[MwbKeyDerivation.SaltSize];
        saltB[^1] = 1;

        MwbKeyDerivation.DeriveSaltedKey("otak-kvm-test-code-0001", saltA)
            .ShouldNotBe(MwbKeyDerivation.DeriveSaltedKey("otak-kvm-test-code-0001", saltB));
    }

    [Fact]
    public void DeriveSaltedKey_RejectsWrongSaltLength()
    {
        Should.Throw<ArgumentException>(() =>
            MwbKeyDerivation.DeriveSaltedKey("otak-kvm-test-code-0001", new byte[MwbKeyDerivation.SaltSize - 1]));
    }

    [Fact]
    public void DeriveKey_RefusesSaltedScheme()
    {
        // PowerToys 0.101+ has no fixed key: each stream header carries its salt.
        Should.Throw<ArgumentException>(() =>
            MwbKeyDerivation.DeriveKey("otak-kvm-test-code-0001", MwbCompat.PowerToysSalted));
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
