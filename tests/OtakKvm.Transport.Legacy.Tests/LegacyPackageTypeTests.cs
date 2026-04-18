using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Transport.Legacy.Tests;

public class LegacyPackageTypeTests
{
    public static IEnumerable<object[]> BigPackageTypes()
    {
        yield return [LegacyPackageType.Hello];
        yield return [LegacyPackageType.Awake];
        yield return [LegacyPackageType.Heartbeat];
        yield return [LegacyPackageType.HeartbeatEx];
        yield return [LegacyPackageType.HeartbeatExL2];
        yield return [LegacyPackageType.HeartbeatExL3];
        yield return [LegacyPackageType.Handshake];
        yield return [LegacyPackageType.HandshakeAck];
        yield return [LegacyPackageType.ClipboardPush];
        yield return [LegacyPackageType.Clipboard];
        yield return [LegacyPackageType.ClipboardAsk];
        yield return [LegacyPackageType.ClipboardImage];
        yield return [LegacyPackageType.ClipboardText];
        yield return [LegacyPackageType.ClipboardDataEnd];
    }

    public static IEnumerable<object[]> SmallPackageTypes()
    {
        yield return [LegacyPackageType.Hi];
        yield return [LegacyPackageType.ByeBye];
        yield return [LegacyPackageType.HideMouse];
        yield return [LegacyPackageType.Mouse];
        yield return [LegacyPackageType.Keyboard];
        yield return [LegacyPackageType.NextMachine];
        yield return [LegacyPackageType.MachineSwitched];
        yield return [LegacyPackageType.ClipboardDragDrop];
        yield return [LegacyPackageType.ClipboardDragDropEnd];
        yield return [LegacyPackageType.ClipboardDragDropOperation];
        yield return [LegacyPackageType.ExplorerDragDrop];
        yield return [LegacyPackageType.ClipboardCapture];
        yield return [LegacyPackageType.CaptureScreenCommand];
    }

    [Theory]
    [MemberData(nameof(BigPackageTypes))]
    public void IsBigPackage_ReturnsTrueForBigTypes(LegacyPackageType type)
    {
        type.IsBigPackage().ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(SmallPackageTypes))]
    public void IsBigPackage_ReturnsFalseForSmallTypes(LegacyPackageType type)
    {
        type.IsBigPackage().ShouldBeFalse();
    }

    [Fact]
    public void IsBigPackage_MatrixFlag_MakesItBig()
    {
        // MWB treats any type with the Matrix bit set as big.
        var combined = (LegacyPackageType)((int)LegacyPackageType.Matrix | 42);
        combined.IsBigPackage().ShouldBeTrue();
    }

    [Fact]
    public void Enum_ValuesMatchMwbWireContract()
    {
        // Canonical wire values locked in so a refactor cannot accidentally shift them.
        ((int)LegacyPackageType.Hi).ShouldBe(2);
        ((int)LegacyPackageType.Hello).ShouldBe(3);
        ((int)LegacyPackageType.ByeBye).ShouldBe(4);
        ((int)LegacyPackageType.Heartbeat).ShouldBe(20);
        ((int)LegacyPackageType.Keyboard).ShouldBe(122);
        ((int)LegacyPackageType.Mouse).ShouldBe(123);
        ((int)LegacyPackageType.Handshake).ShouldBe(126);
        ((int)LegacyPackageType.HandshakeAck).ShouldBe(127);
        ((int)LegacyPackageType.Matrix).ShouldBe(128);
        ((int)LegacyPackageType.Invalid).ShouldBe(0xFF);
        ((int)LegacyPackageType.Error).ShouldBe(0xFE);
    }
}
