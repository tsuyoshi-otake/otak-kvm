using System.Numerics;
using OtakKvm.Core;
using OtakKvm.Transport.Native.Pairing;

namespace OtakKvm.Transport.Native.Tests;

/// <summary>
/// #28: SPAKE2 over the invitation code. Both sides confirm each other only
/// with the same code and the same view of the machines and certificates,
/// and a share outside the prime-order subgroup is refused.
/// </summary>
public sealed class Spake2Tests
{
    private static readonly PairingParty Joiner = new(new MachineId(0x2222u), "JOINER", new string('A', 64));
    private static readonly PairingParty Inviter = new(new MachineId(0x1111u), "INVITER", new string('B', 64));

    [Fact]
    public void SameCode_BothSidesConfirmEachOther()
    {
        var (joiner, inviter) = Run("123456", "123456", Joiner, Inviter, Joiner, Inviter);

        joiner.Verify(inviter.Mine).ShouldBeTrue();
        inviter.Verify(joiner.Mine).ShouldBeTrue();
        joiner.Mine.Length.ShouldBe(Spake2.ConfirmationBytes);
        joiner.Mine.ShouldNotBe(inviter.Mine, "each direction has its own confirmation");
        joiner.Verify(joiner.Mine).ShouldBeFalse("a reflected confirmation is not the peer's");
    }

    [Fact]
    public void WrongCode_NeitherSideConfirms()
    {
        var (joiner, inviter) = Run("123456", "123457", Joiner, Inviter, Joiner, Inviter);

        joiner.Verify(inviter.Mine).ShouldBeFalse();
        inviter.Verify(joiner.Mine).ShouldBeFalse();
    }

    public static TheoryData<string> Views => ["InviterFingerprint", "JoinerFingerprint", "InviterId", "JoinerId", "InviterName", "JoinerName"];

    // A relay that terminates TLS shows each side another certificate; a
    // fake machine sends another id or name. Either way the transcripts differ.
    [Theory]
    [MemberData(nameof(Views))]
    public void DifferentViewOfTheParties_NeitherSideConfirms(string differs)
    {
        var joinerSeesJoiner = Joiner;
        var joinerSeesInviter = Inviter;
        switch (differs)
        {
            case "InviterFingerprint": joinerSeesInviter = Inviter with { FingerprintHex = new string('C', 64) }; break;
            case "JoinerFingerprint": joinerSeesJoiner = Joiner with { FingerprintHex = new string('C', 64) }; break;
            case "InviterId": joinerSeesInviter = Inviter with { Id = new MachineId(0x1112u) }; break;
            case "JoinerId": joinerSeesJoiner = Joiner with { Id = new MachineId(0x2223u) }; break;
            case "InviterName": joinerSeesInviter = Inviter with { DisplayName = "INVITER2" }; break;
            case "JoinerName": joinerSeesJoiner = Joiner with { DisplayName = "JOINER2" }; break;
        }

        var (joiner, inviter) = Run("123456", "123456", joinerSeesJoiner, joinerSeesInviter, Joiner, Inviter);

        joiner.Verify(inviter.Mine).ShouldBeFalse();
        inviter.Verify(joiner.Mine).ShouldBeFalse();
    }

    [Fact]
    public void FingerprintCase_DoesNotMatter()
    {
        var lower = Inviter with { FingerprintHex = "ab" + new string('c', 62) };
        var upper = Inviter with { FingerprintHex = "AB" + new string('C', 62) };

        var (joiner, inviter) = Run("123456", "123456", Joiner, lower, Joiner, upper);

        joiner.Verify(inviter.Mine).ShouldBeTrue();
    }

    [Fact]
    public void EachRun_HasAFreshShareAndConfirmations()
    {
        var first = Run("123456", "123456", Joiner, Inviter, Joiner, Inviter);
        var second = Run("123456", "123456", Joiner, Inviter, Joiner, Inviter);

        Spake2.Start(Spake2Role.Joiner, "123456").Share
            .ShouldNotBe(Spake2.Start(Spake2Role.Joiner, "123456").Share);
        first.Joiner.Mine.ShouldNotBe(second.Joiner.Mine);
        first.Joiner.Verify(second.Inviter.Mine).ShouldBeFalse();
    }

    [Fact]
    public void Share_IsBlindedByTheCodeAndTheRole()
    {
        var scalar = new BigInteger(123456789);
        var share = Spake2.StartWithScalar(Spake2Role.Joiner, "123456", scalar).Share;

        Spake2.StartWithScalar(Spake2Role.Joiner, "123456", scalar).Share.ShouldBe(share);
        Spake2.StartWithScalar(Spake2Role.Joiner, "123457", scalar).Share.ShouldNotBe(share);
        Spake2.StartWithScalar(Spake2Role.Inviter, "123456", scalar).Share.ShouldNotBe(share);
        share.ShouldNotBe(Spake2.Encode(BigInteger.ModPow(2, scalar, Spake2.P)), "the share is g^x times M^w, not g^x");
        Spake2.TryDecodeElement(share, out _).ShouldBeTrue();
        share.Length.ShouldBe(Spake2.ElementBytes);
    }

    [Fact]
    public void BlindingPoints_AreDistinctSubgroupElements()
    {
        Spake2.M.ShouldNotBe(Spake2.N);
        Spake2.TryDecodeElement(Spake2.Encode(Spake2.M), out _).ShouldBeTrue();
        Spake2.TryDecodeElement(Spake2.Encode(Spake2.N), out _).ShouldBeTrue();
        Spake2.Q.ShouldBe((Spake2.P - 1) / 2);
    }

    public static TheoryData<string> InvalidShares =>
        ["Zero", "One", "PMinusOne", "PMinusTwo", "P", "Short", "Long", "Empty"];

    // p - 1 has order 2 and p - 2 is a non-residue (order 2q): neither is in
    // the subgroup, and accepting them would leak bits of the scalar.
    [Theory]
    [MemberData(nameof(InvalidShares))]
    public void InvalidShare_IsRefused(string kind)
    {
        var share = kind switch
        {
            "Zero" => Spake2.Encode(BigInteger.Zero),
            "One" => Spake2.Encode(BigInteger.One),
            "PMinusOne" => Spake2.Encode(Spake2.P - 1),
            "PMinusTwo" => Spake2.Encode(Spake2.P - 2),
            "P" => Spake2.Encode(Spake2.P),
            "Short" => Spake2.Start(Spake2Role.Inviter, "123456").Share[1..],
            "Long" => [0, .. Spake2.Start(Spake2Role.Inviter, "123456").Share],
            _ => [],
        };
        var joiner = Spake2.Start(Spake2Role.Joiner, "123456");

        joiner.TryFinish(share, Joiner, Inviter, out var confirmation).ShouldBeFalse();
        confirmation.ShouldBeNull();
        Spake2.TryDecodeElement(share, out _).ShouldBeFalse();
    }

    // N^w unblinds to the identity: the shared key would not depend on this
    // side's scalar, so the run is refused.
    [Fact]
    public void ShareThatUnblindsToTheIdentity_IsRefused()
    {
        var share = Spake2.Encode(BigInteger.ModPow(Spake2.N, Spake2.DeriveW("123456"), Spake2.P));
        var joiner = Spake2.Start(Spake2Role.Joiner, "123456");

        Spake2.TryDecodeElement(share, out _).ShouldBeTrue();
        joiner.TryFinish(share, Joiner, Inviter, out var confirmation).ShouldBeFalse();
        confirmation.ShouldBeNull();
    }

    [Fact]
    public void Encode_IsFixedWidthBigEndian_AndDecodesBack()
    {
        var encoded = Spake2.Encode(4);

        encoded.Length.ShouldBe(Spake2.ElementBytes);
        encoded[^1].ShouldBe((byte)4);
        encoded[..^1].ShouldAllBe(b => b == 0);
        Spake2.TryDecodeElement(encoded, out var value).ShouldBeTrue("4 = 2^2 is in the subgroup");
        value.ShouldBe(new BigInteger(4));
    }

    [Fact]
    public void ScalarOutOfRange_Throws()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => Spake2.StartWithScalar(Spake2Role.Joiner, "123456", BigInteger.Zero));
        Should.Throw<ArgumentOutOfRangeException>(() => Spake2.StartWithScalar(Spake2Role.Joiner, "123456", Spake2.Q));
        Should.Throw<ArgumentException>(() => Spake2.Start(Spake2Role.Joiner, ""));
    }

    private static (Spake2Confirmation Joiner, Spake2Confirmation Inviter) Run(
        string joinerCode, string inviterCode,
        PairingParty joinerSeesJoiner, PairingParty joinerSeesInviter,
        PairingParty inviterSeesJoiner, PairingParty inviterSeesInviter)
    {
        var joiner = Spake2.Start(Spake2Role.Joiner, joinerCode);
        var inviter = Spake2.Start(Spake2Role.Inviter, inviterCode);

        inviter.TryFinish(joiner.Share, inviterSeesJoiner, inviterSeesInviter, out var fromInviter).ShouldBeTrue();
        joiner.TryFinish(inviter.Share, joinerSeesJoiner, joinerSeesInviter, out var fromJoiner).ShouldBeTrue();
        return (fromJoiner, fromInviter);
    }
}
