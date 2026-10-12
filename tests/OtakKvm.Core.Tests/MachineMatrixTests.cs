using System.Collections.Immutable;
using OtakKvm.Core;

namespace OtakKvm.Core.Tests;

public class MachineMatrixTests
{
    [Fact]
    public void Empty_HasNoSlots()
    {
        var m = MachineMatrix.Empty(4, 4);
        m.Width.ShouldBe(4);
        m.Height.ShouldBe(4);
        m.Slots.ShouldBeEmpty();
    }

    [Fact]
    public void WithSlot_AddsMachine()
    {
        var id = new MachineId(42);
        var m = MachineMatrix.Empty(2, 2).WithSlot(1, 0, id);
        m.At(1, 0).ShouldBe(id);
        m.At(0, 0).ShouldBe(MachineId.None);
    }

    [Fact]
    public void Constructor_RejectsSlotsOutsideBounds()
    {
        var slots = ImmutableDictionary.CreateBuilder<(int, int), MachineId>();
        slots[(5, 5)] = new MachineId(1);
        Should.Throw<ArgumentException>(() => new MachineMatrix(2, 2, slots.ToImmutable()));
    }

    [Fact]
    public void Constructor_RejectsAMachineInTwoSlots()
    {
        // Its neighbours would depend on dictionary order (#12).
        var slots = ImmutableDictionary.CreateBuilder<(int, int), MachineId>();
        slots[(0, 0)] = new MachineId(1);
        slots[(1, 1)] = new MachineId(1);
        Should.Throw<ArgumentException>(() => new MachineMatrix(2, 2, slots.ToImmutable()));
    }

    [Fact]
    public void WithSlot_PlacingAMachineASecondTime_Throws_AndEmptyCellsMayRepeat()
    {
        var m = MachineMatrix.Empty(2, 2).WithSlot(0, 0, new MachineId(7));
        Should.Throw<ArgumentException>(() => m.WithSlot(1, 0, new MachineId(7)));
        m.WithSlot(1, 0, MachineId.None).WithSlot(1, 1, MachineId.None).Slots.Count.ShouldBe(3);
    }

    [Fact]
    public void ProjectForLegacy_PutsPeerAtOriginAndCollapsesOthers()
    {
        var self = new MachineId(1);
        var legacy = new MachineId(2);
        var other = new MachineId(3);
        var far = new MachineId(4);

        var m = MachineMatrix.Empty(4, 4)
            .WithSlot(0, 0, self)
            .WithSlot(3, 3, legacy)
            .WithSlot(3, 2, other)
            .WithSlot(0, 3, far);

        var projected = m.ProjectForLegacy(legacy);

        projected.Width.ShouldBe(2);
        projected.Height.ShouldBe(2);
        projected.At(0, 0).ShouldBe(legacy);
        projected.Slots.Values.ShouldContain(other);
        projected.Slots.Values.ShouldContain(self);
        projected.Slots.Values.ShouldContain(far);
    }

    [Fact]
    public void ProjectForLegacy_ReturnsEmptyIfPeerMissing()
    {
        var m = MachineMatrix.Empty(4, 4).WithSlot(0, 0, new MachineId(1));
        var projected = m.ProjectForLegacy(new MachineId(999));
        projected.Slots.ShouldBeEmpty();
    }
}
