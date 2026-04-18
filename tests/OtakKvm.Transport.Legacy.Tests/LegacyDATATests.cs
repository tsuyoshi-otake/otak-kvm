using System.Runtime.InteropServices;
using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Transport.Legacy.Tests;

public class LegacyDATATests
{
    [Fact]
    public void StructSize_Is64Bytes()
    {
        Marshal.SizeOf<LegacyDATA>().ShouldBe(64);
    }

    [Fact]
    public void Constants_MatchMwbPackageSizes()
    {
        LegacyDATA.SmallSize.ShouldBe(32);
        LegacyDATA.BigSize.ShouldBe(64);
    }

    [Fact]
    public void FieldOffsets_MatchProtocolSpec()
    {
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.Type)).ToInt32().ShouldBe(0);
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.Id)).ToInt32().ShouldBe(4);
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.Src)).ToInt32().ShouldBe(8);
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.Des)).ToInt32().ShouldBe(12);

        // Union at offset 16
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.DateTime)).ToInt32().ShouldBe(16);
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.Md)).ToInt32().ShouldBe(16);
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.Machine1)).ToInt32().ShouldBe(16);
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.PostAction)).ToInt32().ShouldBe(16);

        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.Machine2)).ToInt32().ShouldBe(20);
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.Machine3)).ToInt32().ShouldBe(24);
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.Machine4)).ToInt32().ShouldBe(28);

        // KEYBDDATA overlaps with Machine3/4
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.Kd)).ToInt32().ShouldBe(24);

        // MachineName big-packet extension (32-63)
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.MachineNameP1)).ToInt32().ShouldBe(32);
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.MachineNameP2)).ToInt32().ShouldBe(40);
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.MachineNameP3)).ToInt32().ShouldBe(48);
        Marshal.OffsetOf<LegacyDATA>(nameof(LegacyDATA.MachineNameP4)).ToInt32().ShouldBe(56);
    }

    [Fact]
    public void SubStruct_Sizes_Sequential()
    {
        Marshal.SizeOf<MouseData>().ShouldBe(16);
        Marshal.SizeOf<KeybdData>().ShouldBe(8);
    }

    [Fact]
    public void Union_MdSetsMachine1()
    {
        // Md.X occupies offset 16 (4 bytes), same as Machine1.
        var data = new LegacyDATA
        {
            Type = LegacyPackageType.Mouse,
            Md = new MouseData { X = 0x11223344, Y = 2, WheelDelta = 3, DwFlags = 4 },
        };

        data.Machine1.ShouldBe(0x11223344u);
        data.Machine2.ShouldBe(2u);
        data.Machine3.ShouldBe(3u);
        data.Machine4.ShouldBe(4u);
    }

    [Fact]
    public void Union_KdSitsAtOffset24()
    {
        var data = new LegacyDATA
        {
            Type = LegacyPackageType.Keyboard,
            Kd = new KeybdData { WVk = 0x41, DwFlags = 0x80 },
        };

        // Kd overlays Machine3/Machine4
        data.Machine3.ShouldBe(0x41u);
        data.Machine4.ShouldBe(0x80u);
    }

    [Fact]
    public void Roundtrip_MouseEvent_PreservesBytes()
    {
        var source = new LegacyDATA
        {
            Type = LegacyPackageType.Mouse,
            Id = 42,
            Src = 0xDEADBEEF,
            Des = 0xCAFEBABE,
            Md = new MouseData { X = 1000, Y = -2000, WheelDelta = 120, DwFlags = 0x0200 },
        };

        Span<byte> buffer = stackalloc byte[LegacyDATA.BigSize];
        source.CopyTo(buffer);

        var restored = LegacyDATA.FromBytes(buffer);
        restored.Type.ShouldBe(LegacyPackageType.Mouse);
        restored.Id.ShouldBe(42);
        restored.Src.ShouldBe(0xDEADBEEFu);
        restored.Des.ShouldBe(0xCAFEBABEu);
        restored.Md.X.ShouldBe(1000);
        restored.Md.Y.ShouldBe(-2000);
        restored.Md.WheelDelta.ShouldBe(120);
        restored.Md.DwFlags.ShouldBe(0x0200);
    }

    [Fact]
    public void Roundtrip_HandshakePreservesMachineNonces()
    {
        var source = new LegacyDATA
        {
            Type = LegacyPackageType.Handshake,
            Id = 0,
            Src = 123,
            Des = 0,
            Machine1 = 0xAAAAAAAA,
            Machine2 = 0xBBBBBBBB,
            Machine3 = 0xCCCCCCCC,
            Machine4 = 0xDDDDDDDD,
        };
        source.WriteMachineName("HOST-A");

        Span<byte> buffer = stackalloc byte[LegacyDATA.BigSize];
        source.CopyTo(buffer);

        var restored = LegacyDATA.FromBytes(buffer);
        restored.Machine1.ShouldBe(0xAAAAAAAAu);
        restored.Machine2.ShouldBe(0xBBBBBBBBu);
        restored.Machine3.ShouldBe(0xCCCCCCCCu);
        restored.Machine4.ShouldBe(0xDDDDDDDDu);
        restored.ReadMachineName().ShouldBe("HOST-A");
    }

    [Fact]
    public void WireSize_SmallTypeIs32_BigTypeIs64()
    {
        new LegacyDATA { Type = LegacyPackageType.Mouse }.WireSize.ShouldBe(32);
        new LegacyDATA { Type = LegacyPackageType.Keyboard }.WireSize.ShouldBe(32);
        new LegacyDATA { Type = LegacyPackageType.Hello }.WireSize.ShouldBe(64);
        new LegacyDATA { Type = LegacyPackageType.Handshake }.WireSize.ShouldBe(64);
    }

    [Fact]
    public void MachineName_WriteRead_Roundtrip()
    {
        var data = default(LegacyDATA);
        data.WriteMachineName("alpha-03");

        data.ReadMachineName().ShouldBe("alpha-03");
    }

    [Fact]
    public void MachineName_OverlengthIsTruncated()
    {
        var data = default(LegacyDATA);
        data.WriteMachineName(new string('x', 40));

        data.ReadMachineName().Length.ShouldBe(32);
    }

    [Fact]
    public void MachineName_EmptyYieldsEmptyString()
    {
        var data = default(LegacyDATA);
        data.WriteMachineName(string.Empty);

        data.ReadMachineName().ShouldBe(string.Empty);
    }

    [Fact]
    public void CopyTo_ShortBuffer_Throws()
    {
        var data = new LegacyDATA { Type = LegacyPackageType.Mouse };
        byte[] dest = new byte[10];
        Should.Throw<ArgumentException>(() => data.CopyTo(dest));
    }

    [Fact]
    public void FromBytes_ShortBuffer_Throws()
    {
        byte[] src = new byte[10];
        Should.Throw<ArgumentException>(() => LegacyDATA.FromBytes(src));
    }
}
