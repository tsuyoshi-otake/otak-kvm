using System.Net.NetworkInformation;
using OtakKvm.Core;

namespace OtakKvm.Core.Tests;

public class MachineIdTests
{
    [Fact]
    public void FromMachine_IsDeterministic()
    {
        var mac = PhysicalAddress.Parse("AA-BB-CC-DD-EE-FF");
        var a = MachineId.FromMachine("HOSTNAME", mac);
        var b = MachineId.FromMachine("HOSTNAME", mac);
        a.ShouldBe(b);
    }

    [Fact]
    public void FromMachine_DiffersForDifferentHosts()
    {
        var mac = PhysicalAddress.Parse("AA-BB-CC-DD-EE-FF");
        var a = MachineId.FromMachine("ALPHA", mac);
        var b = MachineId.FromMachine("BRAVO", mac);
        a.ShouldNotBe(b);
    }

    [Fact]
    public void FromMachine_DiffersForDifferentMacs()
    {
        var a = MachineId.FromMachine("HOSTNAME", PhysicalAddress.Parse("AA-AA-AA-AA-AA-AA"));
        var b = MachineId.FromMachine("HOSTNAME", PhysicalAddress.Parse("BB-BB-BB-BB-BB-BB"));
        a.ShouldNotBe(b);
    }

    [Fact]
    public void NewRandom_IsNonZeroAndDistinct()
    {
        var a = MachineId.NewRandom();
        var b = MachineId.NewRandom();
        a.ShouldNotBe(MachineId.None);
        a.ShouldNotBe(b);
    }

    [Fact]
    public void ToString_RendersAsHex()
    {
        new MachineId(0xDEADBEEF).ToString().ShouldBe("0xDEADBEEF");
    }
}
