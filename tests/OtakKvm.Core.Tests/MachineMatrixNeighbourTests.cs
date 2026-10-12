using System.Collections.Immutable;
using OtakKvm.Core;

namespace OtakKvm.Core.Tests;

public sealed class MachineMatrixNeighbourTests
{
    private static readonly MachineId A = new(0x0A0A0A0A);
    private static readonly MachineId B = new(0x0B0B0B0B);
    private static readonly MachineId C = new(0x0C0C0C0C);
    private static readonly MachineId D = new(0x0D0D0D0D);

    private static MachineMatrix Line()
    {
        // A | B | C | D  on a 4x1 matrix (y=0).
        var slots = ImmutableDictionary.CreateBuilder<(int, int), MachineId>();
        slots[(0, 0)] = A;
        slots[(1, 0)] = B;
        slots[(2, 0)] = C;
        slots[(3, 0)] = D;
        return new MachineMatrix(4, 1, slots.ToImmutable());
    }

    private static readonly Func<MachineId, bool> All = _ => true;

    private static MachineId Next(MachineMatrix m, MachineId from, MachineMatrix.Direction direction) =>
        m.FindNeighbour(from, direction, All, out _);

    [Fact]
    public void FindNeighbour_Right_WorksAcrossLine()
    {
        var m = Line();
        Assert.Equal(B, Next(m, A, MachineMatrix.Direction.Right));
        Assert.Equal(C, Next(m, B, MachineMatrix.Direction.Right));
        Assert.Equal(D, Next(m, C, MachineMatrix.Direction.Right));
        // End of line → None, no wrap-around
        Assert.Equal(MachineId.None, Next(m, D, MachineMatrix.Direction.Right));
    }

    [Fact]
    public void FindNeighbour_Left_Mirrored()
    {
        var m = Line();
        Assert.Equal(C, Next(m, D, MachineMatrix.Direction.Left));
        Assert.Equal(MachineId.None, Next(m, A, MachineMatrix.Direction.Left));
    }

    [Fact]
    public void FindNeighbour_NoVerticalNeighbours_InSingleRowMatrix()
    {
        var m = Line();
        Assert.Equal(MachineId.None, Next(m, B, MachineMatrix.Direction.Up));
        Assert.Equal(MachineId.None, Next(m, B, MachineMatrix.Direction.Down));
    }

    [Fact]
    public void FindNeighbour_UnknownMachine_ReturnsNone()
    {
        var m = Line();
        Assert.Equal(MachineId.None, Next(m, new MachineId(0xDEADBEEF), MachineMatrix.Direction.Right));
    }

    [Fact]
    public void FindNeighbour_AllUsable_SkipsNothing()
    {
        Line().FindNeighbour(A, MachineMatrix.Direction.Right, All, out var skipped).ShouldBe(B);
        skipped.ShouldBe(MachineId.None);
    }

    [Fact]
    public void FindNeighbour_PassesOverAMachineThatIsNotUsable_AndNamesIt()
    {
        // #11: B is a slot left by a PC that is offline or reconnected
        // under a new id; C behind it is still reachable from A.
        var found = Line().FindNeighbour(A, MachineMatrix.Direction.Right, id => id != B, out var skipped);

        found.ShouldBe(C);
        skipped.ShouldBe(B);
    }

    [Fact]
    public void FindNeighbour_NothingUsableBeyond_ReturnsNone_AndNamesTheNearestSkipped()
    {
        var found = Line().FindNeighbour(A, MachineMatrix.Direction.Right, id => id == A, out var skipped);

        found.ShouldBe(MachineId.None);
        skipped.ShouldBe(B);
    }

    [Fact]
    public void FindNeighbour_PassesOverEmptyCells_WithoutNamingThem()
    {
        // A | _ | C | (explicitly empty): a removed ghost leaves a gap that
        // must not hide C, and an empty cell is not "skipped".
        var m = Line().WithoutSlot(1, 0).WithSlot(3, 0, MachineId.None);

        m.FindNeighbour(A, MachineMatrix.Direction.Right, All, out var skipped).ShouldBe(C);
        skipped.ShouldBe(MachineId.None);
        m.FindNeighbour(C, MachineMatrix.Direction.Right, All, out skipped).ShouldBe(MachineId.None);
        skipped.ShouldBe(MachineId.None);
        m.FindNeighbour(C, MachineMatrix.Direction.Left, All, out _).ShouldBe(A);
    }

    [Fact]
    public void FindNeighbour_WalksColumns_TheSameWay()
    {
        // A over B over C in one column.
        var slots = ImmutableDictionary.CreateBuilder<(int, int), MachineId>();
        slots[(0, 0)] = A;
        slots[(0, 1)] = B;
        slots[(0, 2)] = C;
        var m = new MachineMatrix(1, 3, slots.ToImmutable());

        m.FindNeighbour(A, MachineMatrix.Direction.Down, id => id != B, out var skipped).ShouldBe(C);
        skipped.ShouldBe(B);
        m.FindNeighbour(C, MachineMatrix.Direction.Up, id => id != B, out _).ShouldBe(A);
        m.FindNeighbour(A, MachineMatrix.Direction.Up, All, out _).ShouldBe(MachineId.None);
        m.FindNeighbour(C, MachineMatrix.Direction.Down, All, out _).ShouldBe(MachineId.None);
        m.FindNeighbour(B, MachineMatrix.Direction.Left, All, out _).ShouldBe(MachineId.None);
    }

    [Fact]
    public void FindNeighbour_AsksOnlyAboutMachinesAheadInOrder_AndStopsAtTheFirstUsable()
    {
        var asked = new List<MachineId>();

        Line().FindNeighbour(B, MachineMatrix.Direction.Right, id => { asked.Add(id); return id == D; }, out _)
            .ShouldBe(D);

        asked.ShouldBe([C, D]);
    }

    [Fact]
    public void FindNeighbour_WithoutAPredicate_Throws()
    {
        Should.Throw<ArgumentNullException>(() => Line().FindNeighbour(A, MachineMatrix.Direction.Right, null!, out _));
    }

    [Fact]
    public void GetByIndex_ReturnsInReadingOrder()
    {
        var m = Line();
        Assert.Equal(A, m.GetByIndex(0));
        Assert.Equal(B, m.GetByIndex(1));
        Assert.Equal(C, m.GetByIndex(2));
        Assert.Equal(D, m.GetByIndex(3));
        Assert.Equal(MachineId.None, m.GetByIndex(4));
        Assert.Equal(MachineId.None, m.GetByIndex(-1));
    }

    [Fact]
    public void GetByIndex_2DMatrix_RowMajor()
    {
        var slots = ImmutableDictionary.CreateBuilder<(int, int), MachineId>();
        slots[(0, 0)] = A;
        slots[(1, 0)] = B;
        slots[(0, 1)] = C;
        slots[(1, 1)] = D;
        var m = new MachineMatrix(2, 2, slots.ToImmutable());

        Assert.Equal(A, m.GetByIndex(0)); // (0,0)
        Assert.Equal(B, m.GetByIndex(1)); // (1,0)
        Assert.Equal(C, m.GetByIndex(2)); // (0,1)
        Assert.Equal(D, m.GetByIndex(3)); // (1,1)
    }
}
