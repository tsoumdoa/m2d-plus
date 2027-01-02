using M2DPlus.Core.Experimental.SurfaceMeshing;
using Rhino.Geometry;

namespace M2DPlus.Rhino.Experimental.Shared;

/// <summary>Reads a Brep into plain numbers for <see cref="BodyMesher"/>. It never changes the Brep. Inside Rhino's own process
/// read one after another; our workers may read in parallel, as long as each Brep is read by one thread only.</summary>
internal static class BrepReader
{
    /// <param name="meshTolerance">A trim that has to be rebuilt stays within about a tenth of this, measured on the surface.</param>
    /// <returns>The body, or null and the reason why it needs Rhino's mesher.</returns>
    internal static BodyData? Read(Brep brep, double meshTolerance, out string? failure)
    {
        failure = null;
        try
        {
            var edges = new EdgeData[brep.Edges.Count];
            for (var e = 0; e < edges.Length; e++)
            {
                var edge = brep.Edges[e];
                // An edge without a stated tolerance holds a large negative number.
                edges[e] = new(Curve(edge, 3), Math.Max(0, edge.Tolerance));
            }
            var faces = new FaceData[brep.Faces.Count];
            for (var f = 0; f < faces.Length; f++) faces[f] = Face(brep.Faces[f], meshTolerance / 10);
            return new(edges, faces);
        }
        catch (Unreadable reason) { failure = reason.Message; return null; }
        // A damaged Brep can fail anywhere. Rhino's mesher may still cope with it.
        catch (Exception error) when (ProjectionRoute.CanFallback(error)) { failure = "reading failed: " + error.GetType().Name; return null; }
    }

    /// <summary>A curve is a body with one edge and no faces.</summary>
    internal static BodyData? Read(Curve curve, out string? failure)
    {
        failure = null;
        try { return new([new(Curve(curve, 3), 0)], []); }
        catch (Unreadable reason) { failure = reason.Message; return null; }
    }

    private sealed class Unreadable(string reason) : Exception(reason);

    private static FaceData Face(BrepFace face, double error)
    {
        var surface = face.UnderlyingSurface() ?? throw new Unreadable("a face has no surface");
        using var nurbs = surface.ToNurbsSurface(0, out var accuracy);
        if (nurbs is null || accuracy == 0) throw new Unreadable("a surface has no NURBS form");
        var loops = new List<TrimData[]>();
        foreach (var loop in face.Loops)
        {
            // Curves and points that only lie on the face do not bound it.
            if (loop.LoopType is BrepLoopType.CurveOnSurface or BrepLoopType.PointOnSurface) continue;
            loops.Add([.. loop.Trims.Select(trim =>
            {
                var edge = trim.Edge;
                if (edge is null && trim.TrimType != BrepTrimType.Singular) throw new Unreadable("a trim has no edge");
                // Round surfaces run by angle and their NURBS form does not. Their trims run by angle too.
                return new TrimData(accuracy == 1 ? Curve(trim, 2) : Converted(trim, surface, nurbs, error), edge?.EdgeIndex ?? -1, edge is not null && trim.IsReversed());
            })]);
        }
        if (loops.Count == 0 || loops.Any(l => l.Length == 0)) throw new Unreadable("a face has no boundary");
        return new(Surface(nurbs), [.. loops]);
    }

    private static SurfaceData Surface(NurbsSurface nurbs)
    {
        var from = nurbs.Points; int countU = from.CountU, countV = from.CountV; var points = new double[4 * countU * countV];
        for (var u = 0; u < countU; u++)
            for (var v = 0; v < countV; v++)
            {
                if (!from.GetPoint(u, v, out Point4d p)) throw new Unreadable("a surface has no control points");
                var at = 4 * (u * countV + v); (points[at], points[at + 1], points[at + 2], points[at + 3]) = (p.X, p.Y, p.Z, p.W);
            }
        return new(nurbs.Degree(0), nurbs.Degree(1), countU, countV, Finite([.. nurbs.KnotsU]), Finite([.. nurbs.KnotsV]), Finite(points));
    }

    internal static CurveData Curve(Curve curve, int dimension)
    {
        using var nurbs = curve.ToNurbsCurve() ?? throw new Unreadable(dimension == 3 ? "an edge has no NURBS form" : "a trim has no NURBS form");
        // Every count and every number is a call into Rhino, and an owner model has millions of them.
        var from = nurbs.Points; var count = from.Count; var points = new double[count * (dimension + 1)];
        for (int i = 0, at = 0; i < count; i++)
        {
            if (!from.GetPoint(i, out Point4d p)) throw new Unreadable("a curve has no control points");
            points[at++] = p.X; points[at++] = p.Y; if (dimension == 3) points[at++] = p.Z; points[at++] = p.W;
        }
        var knots = new double[count + nurbs.Degree - 1]; var knotList = nurbs.Knots;
        for (var i = 0; i < knots.Length; i++) knots[i] = knotList[i];
        return new(dimension, nurbs.Degree, Finite(knots), Finite(points));
    }

    /// <summary>The trim in the parameters of the NURBS form, as straight pieces. Most trims follow a side of the surface and stay one piece.</summary>
    private static CurveData Converted(BrepTrim trim, Surface surface, NurbsSurface nurbs, double error)
    {
        var knots = new List<double>(); var points = new List<double>();
        Point2d At(double t)
        {
            var p = trim.PointAt(t);
            return surface.GetNurbsFormParameterFromSurfaceParameter(p.X, p.Y, out var u, out var v) ? new(u, v) : throw new Unreadable("a trim has no NURBS form");
        }
        void Add(double t, Point2d p) { knots.Add(t); points.Add(p.X); points.Add(p.Y); points.Add(1); }
        bool Near(Point2d p, Point2d from, Point2d to)
        {
            var side = to - from; var length = side * side;
            var foot = from + side * (length > 0 ? Math.Clamp((p - from) * side / length, 0, 1) : 0);
            return p.DistanceTo(foot) < 1e-12 || nurbs.PointAt(p.X, p.Y).DistanceTo(nurbs.PointAt(foot.X, foot.Y)) <= error;
        }
        void Split(double t0, Point2d p0, double t1, Point2d p1, int depth)
        {
            // Not at halves and quarters: at every quarter turn both forms agree, however far apart they are in between.
            if (depth == 0 || Near(At(t0 + (t1 - t0) * .13), p0, p1) && Near(At(t0 + (t1 - t0) * .37), p0, p1) &&
                Near(At(t0 + (t1 - t0) * .61), p0, p1) && Near(At(t0 + (t1 - t0) * .87), p0, p1)) return;
            var middle = (t0 + t1) / 2; var p = At(middle);
            Split(t0, p0, middle, p, depth - 1); Add(middle, p); Split(middle, p, t1, p1, depth - 1);
        }
        var from = trim.Domain.Min; var start = At(from); Add(from, start);
        for (var s = 0; s < trim.SpanCount; s++)
        {
            var to = trim.SpanDomain(s).Max; if (!(to > from)) continue;
            var end = At(to); Split(from, start, to, end, 12); Add(to, end); from = to; start = end;
        }
        return knots.Count < 2 ? throw new Unreadable("a trim has no length") : new(2, 1, Finite([.. knots]), Finite([.. points]));
    }

    private static double[] Finite(double[] values)
    {
        foreach (var v in values) if (!(Math.Abs(v) < 1e300)) throw new Unreadable("a coordinate is not a number"); // Rhino's "unset" is a finite number.
        return values;
    }
}
