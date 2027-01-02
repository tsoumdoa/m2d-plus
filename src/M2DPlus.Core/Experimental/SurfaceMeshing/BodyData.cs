namespace M2DPlus.Core.Experimental.SurfaceMeshing;

// From Breps to triangles without Rhino's mesher. The Rhino side reads each Brep once into these plain records.
// Everything after that is managed work that may use every core in any host. Lengths are in document units.

/// <summary>A NURBS curve: an edge in space, or a trim in the parameters of its face's surface.</summary>
/// <param name="Dimension">3 for an edge, 2 for a trim.</param>
/// <param name="Knots">As in openNURBS: Count + Degree - 1 values, no extra knot at either end. The curve runs from
/// Knots[Degree - 1] to Knots[Count - 1].</param>
/// <param name="Points">Homogeneous: for each control point its coordinates times the weight, then the weight.</param>
public sealed record CurveData(int Dimension, int Degree, double[] Knots, double[] Points)
{
    public int Count => Points.Length / (Dimension + 1);
}

/// <summary>A NURBS surface in the same parameters as the trims of its face.</summary>
/// <param name="KnotsU">As in <see cref="CurveData"/>.</param>
/// <param name="Points">Homogeneous: x w, y w, z w, w. V runs fastest, so control point (u, v) starts at 4 (u CountV + v).</param>
public sealed record SurfaceData(int DegreeU, int DegreeV, int CountU, int CountV, double[] KnotsU, double[] KnotsV, double[] Points);

/// <param name="Tolerance">How far the edge may lie from its faces, as the model says.</param>
public sealed record EdgeData(CurveData Curve, double Tolerance);

/// <param name="Edge">Index into the body's edges, or -1 where the whole trim is one point in space (a pole).</param>
/// <param name="Reversed">The trim runs against its edge.</param>
public sealed record TrimData(CurveData Curve, int Edge, bool Reversed);

/// <param name="Loops">Each loop is a closed chain of trims in order. What lies inside an odd number of loops is the face.</param>
public sealed record FaceData(SurfaceData Surface, TrimData[][] Loops);

public sealed record BodyData(EdgeData[] Edges, FaceData[] Faces);

/// <summary>The triangles of one face. None when the face is smaller than the tolerance can show.</summary>
/// <param name="Points">x, y, z of each corner. Those on the boundary come first, loop after loop and trim after trim.</param>
/// <param name="Triangles">Three corners each. Which way round does not matter.</param>
public sealed record FaceMesh(double[] Points, int[] Triangles)
{
    /// <summary>u, v of each corner on the surface. Empty for a flat face.</summary>
    public double[] Parameters { get; init; } = [];

    /// <summary>The first corner of each trim, in the order of the loops, then the number of corners on the boundary. Along a trim the
    /// corners are the points of its edge. Its last one is the first of the next trim in the loop.</summary>
    public int[] Trims { get; init; } = [];

    /// <summary>Where each boundary corner is on its own trim, in that curve's parameter. Empty for a flat face.</summary>
    public double[] OnTrim { get; init; } = [];

    /// <summary>More triangles, without area: a pole is one place in space, but a whole side in parameters. They join the others there.</summary>
    public int[] AtPoles { get; init; } = [];
}

/// <summary>The points along an edge that the triangles of all its faces share.</summary>
/// <param name="At">The parameter of each on the edge.</param>
/// <param name="Points">x, y, z of each.</param>
public sealed record EdgePoints(double[] At, double[] Points);

/// <summary>One mesh per face, in order, or the reason why this body needs another mesher.</summary>
public sealed record BodyMesh(FaceMesh[] Faces, string? Failure = null)
{
    /// <summary>One per edge, in order.</summary>
    public EdgePoints[] Edges { get; init; } = [];
}
