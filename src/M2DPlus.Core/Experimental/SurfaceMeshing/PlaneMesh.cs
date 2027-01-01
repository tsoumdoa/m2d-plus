namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>
/// Triangles inside closed loops in the plane: Delaunay, except where a side of a loop must be kept. Points can be added until the
/// triangles are good enough. The same input always gives the same triangles. One instance can be built again and again, by one
/// thread at a time, to reuse its memory.
/// </summary>
public sealed class PlaneMesh
{
    /// <summary>Why the last <see cref="Build"/> returned false.</summary>
    public string? Failure { get; private set; }

    /// <summary>The loop corners in the order given, then points where sides cross, then the added points in order.</summary>
    public int PointCount { get; private set; }

    /// <summary>
    /// Starts again with these loops. Inside is what an odd number of loops enclose, and a side that is used twice separates nothing.
    /// Loops may touch, repeat a corner or cross: sides that cross get a point there.
    /// </summary>
    /// <param name="points">x, y of every corner, loop after loop. The last corner joins the first, which is not repeated.</param>
    /// <param name="loops">The first corner of each loop, then the number of corners.</param>
    public bool Build(ReadOnlySpan<double> points, ReadOnlySpan<int> loops)
    { Failure = "not built yet"; PointCount = 0; return false; }

    public (double X, double Y) Point(int index) => throw new NotSupportedException(Failure);

    /// <summary>The next triangle inside the loops that has not been taken yet, anticlockwise. Adding a point makes new ones; those it replaced are never returned.</summary>
    public bool TryTake(out int a, out int b, out int c) { a = b = c = -1; return false; }

    /// <summary>Adds a point, found fastest near the last one added or the triangle last taken. Returns its index, or -1 when it
    /// is not inside the loops or falls on a side or point that is already there.</summary>
    public int Add(double x, double y) => -1;

    /// <summary>All triangles inside the loops, three points each, anticlockwise.</summary>
    public int[] Triangles() => [];
}
