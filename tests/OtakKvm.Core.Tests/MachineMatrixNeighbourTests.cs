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

    [Fact]
    public void GetNeighbour_Right_WorksAcrossLine()
    {
        var m = Line();
        Assert.Equal(B, m.GetNeighbour(A, MachineMatrix.Direction.Right));
        Assert.Equal(C, m.GetNeighbour(B, MachineMatrix.Direction.Right));
        Assert.Equal(D, m.GetNeighbour(C, MachineMatrix.Direction.Right));
        // End of line → None
        Assert.Equal(MachineId.None, m.GetNeighbour(D, MachineMatrix.Direction.Right));
    }

    [Fact]
    public void GetNeighbour_Left_Mirrored()
    {
        var m = Line();
        Assert.Equal(C, m.GetNeighbour(D, MachineMatrix.Direction.Left));
        Assert.Equal(MachineId.None, m.GetNeighbour(A, MachineMatrix.Direction.Left));
    }

    [Fact]
    public void GetNeighbour_NoVerticalNeighbours_InSingleRowMatrix()
    {
        var m = Line();
        Assert.Equal(MachineId.None, m.GetNeighbour(B, MachineMatrix.Direction.Up));
        Assert.Equal(MachineId.None, m.GetNeighbour(B, MachineMatrix.Direction.Down));
    }

    [Fact]
    public void GetNeighbour_UnknownMachine_ReturnsNone()
    {
        var m = Line();
        Assert.Equal(MachineId.None,
            m.GetNeighbour(new MachineId(0xDEADBEEF), MachineMatrix.Direction.Right));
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
