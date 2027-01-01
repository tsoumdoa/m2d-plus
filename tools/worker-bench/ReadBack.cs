using M2DPlus.Core.Experimental.SurfaceMeshing;
using Rhino.Geometry;

/// <summary>Checks a body that was read against the Brep it came from. Rhino does the evaluating: the records are turned back into Rhino's own curves and surfaces.</summary>
internal static class ReadBack
{
    // Not at halves and quarters, where a wrong parameter can be right by accident.
    private static readonly double[] Fractions = [0, .07, .13, .29, .37, .53, .61, .79, .87, 1];

    /// <returns>The furthest a surface lies from the real one, and a trim from its edge beyond what the edge allows or the model's own trim has; then every broken rule.</returns>
    internal static (double Surface, double Trim, List<string> Broken) Compare(Brep brep, BodyData body)
    {
        double surfaceError = 0, trimError = 0; var broken = new List<string>();
        void Rule(bool holds, string text) { if (!holds) broken.Add(text); }
        for (var e = 0; e < body.Edges.Length; e++)
        {
            using var curve = Curve(body.Edges[e].Curve); var edge = brep.Edges[e];
            Rule(curve.PointAtStart.DistanceTo(edge.PointAtStart) < 1e-6 && curve.PointAtEnd.DistanceTo(edge.PointAtEnd) < 1e-6, "an edge runs the wrong way");
            foreach (var f in Fractions) { var p = curve.PointAt(curve.Domain.ParameterAt(f)); if (edge.ClosestPoint(p, out var t)) trimError = Math.Max(trimError, p.DistanceTo(edge.PointAt(t))); }
        }
        for (var f = 0; f < body.Faces.Length; f++)
        {
            var real = brep.Faces[f].UnderlyingSurface(); using var surface = Surface(body.Faces[f].Surface);
            double su = surface.Domain(0).Length, sv = surface.Domain(1).Length;
            foreach (var a in Fractions) foreach (var b in Fractions)
            {
                double u = real.Domain(0).ParameterAt(a), v = real.Domain(1).ParameterAt(b);
                Rule(real.GetNurbsFormParameterFromSurfaceParameter(u, v, out var nu, out var nv), "a surface parameter cannot be converted");
                surfaceError = Math.Max(surfaceError, real.PointAt(u, v).DistanceTo(surface.PointAt(nu, nv)));
            }
            var loops = brep.Faces[f].Loops.Where(l => l.LoopType is not (BrepLoopType.CurveOnSurface or BrepLoopType.PointOnSurface)).ToArray();
            for (var l = 0; l < loops.Length; l++)
            {
                var loop = body.Faces[f].Loops[l];
                for (var i = 0; i < loop.Length; i++)
                {
                    using var trim = Curve(loop[i].Curve); using var next = Curve(loop[(i + 1) % loop.Length].Curve);
                    Point3d end = trim.PointAtEnd, start = next.PointAtStart;
                    Rule(Math.Abs(end.X - start.X) <= 1e-4 * su && Math.Abs(end.Y - start.Y) <= 1e-4 * sv, "a loop does not close");
                    var on = Fractions.Select(t => { var p = trim.PointAt(trim.Domain.ParameterAt(t)); return surface.PointAt(p.X, p.Y); }).ToArray();
                    if (loop[i].Edge < 0) { trimError = Math.Max(trimError, on.Max(p => p.DistanceTo(on[0]))); continue; }
                    var edge = brep.Edges[loop[i].Edge]; var own = loops[l].Trims[i];
                    double Off(Point3d p) => edge.ClosestPoint(p, out var t) ? p.DistanceTo(edge.PointAt(t)) : 0;
                    var allowed = Math.Max(edge.Tolerance, Enumerable.Range(0, 101).Max(k => { var p = own.PointAt(own.Domain.ParameterAt(k / 100.0)); return Off(real.PointAt(p.X, p.Y)); }));
                    var along = new double[on.Length];
                    for (var k = 0; k < on.Length; k++)
                        if (edge.ClosestPoint(on[k], out along[k])) trimError = Math.Max(trimError, on[k].DistanceTo(edge.PointAt(along[k])) - allowed);
                    // The ends of a closed edge are one point, so direction is asked inside.
                    if (edge.GetLength() > 1e-3) Rule(along[2] < along[7] != loop[i].Reversed, "a trim has the wrong direction");
                }
            }
        }
        return (surfaceError, trimError, broken);
    }

    private static NurbsCurve Curve(CurveData data)
    {
        var curve = new NurbsCurve(3, true, data.Degree + 1, data.Count); var at = 0;
        for (var i = 0; i < data.Knots.Length; i++) curve.Knots[i] = data.Knots[i];
        for (var i = 0; i < data.Count; i++)
        {
            double x = data.Points[at++], y = data.Points[at++], z = data.Dimension == 3 ? data.Points[at++] : 0, w = data.Points[at++];
            curve.Points.SetPoint(i, new Point4d(x, y, z, w));
        }
        return curve;
    }
    private static NurbsSurface Surface(SurfaceData data)
    {
        var surface = NurbsSurface.Create(3, true, data.DegreeU + 1, data.DegreeV + 1, data.CountU, data.CountV);
        for (var i = 0; i < data.KnotsU.Length; i++) surface.KnotsU[i] = data.KnotsU[i];
        for (var i = 0; i < data.KnotsV.Length; i++) surface.KnotsV[i] = data.KnotsV[i];
        for (var u = 0; u < data.CountU; u++)
            for (var v = 0; v < data.CountV; v++)
            { var at = 4 * (u * data.CountV + v); surface.Points.SetPoint(u, v, new Point4d(data.Points[at], data.Points[at + 1], data.Points[at + 2], data.Points[at + 3])); }
        return surface;
    }
}
