using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using M2DPlus.Core;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Measurements;
using M2DPlus.Rhino.Experimental.IntervalVisibility;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.Geometry;

/// <summary>Judges a drawing of the component by what is seen in the model as it is now. It reads the model itself, and meshes it five times as
/// fine as M2D+ does.</summary>
internal static class DrawingCheck
{
    /// <param name="section">The view, cut by the front of this box.</param>
    internal static string Judge(RhinoDoc doc, GH_Component component, ViewDrawing drawing, Box? section)
    {
        using var cache = new SceneCache(); using var watch = new DocumentWatch(doc); using var capture = new SceneCapture(doc, watch, null, cache);
        while (!capture.Step(TimeSpan.FromSeconds(30))) { }
        using var lease = capture.Accept(); var scene = lease.Value; double unit = 1 / scene.MillimetresPerUnit, mesh = .02 * unit;
        var sources = scene.TransportLeaves.Select(l => (Leaf: l, Split: ShapeReader.Split(PreparedScene.Combined(l.Chain)))).ToArray();
        var keys = sources.Select(s => new ShapeReader.Key(s.Leaf.Key, s.Split.Form, mesh, scene.AngleTolerance)).ToArray();
        var wanted = keys.Zip(sources).DistinctBy(k => k.First).Select(k => (k.First, k.Second.Leaf)).ToArray();
        var shapes = wanted.Zip(ShapeReader.Mesh(ShapeReader.Read(wanted, default), mesh, scene.AngleTolerance, new(), (_, _) => { })).ToDictionary(p => p.First.First, p => p.Second.Shape);

        var plane = drawing.Frame.Plane; Vector3d x = plane.XAxis, y = plane.YAxis, z = plane.ZAxis; double Along(Vector3d axis, Point3d p) => axis.X * p.X + axis.Y * p.Y + axis.Z * p.Z;
        var view = new DrawnView(new(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0), double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity, double.PositiveInfinity, double.PositiveInfinity,
            drawing.Tolerance, .1 * unit, 0, true);
        if (section is { } box && box.GetCorners() is var corners)
            view = view with { Cut = corners.Max(p => Along(z, p)), Far = corners.Min(p => Along(z, p)), X0 = corners.Min(p => Along(x, p)), X1 = corners.Max(p => Along(x, p)), Y0 = corners.Min(p => Along(y, p)), Y1 = corners.Max(p => Along(y, p)) };

        string Name(string identity, int[] path) => identity + "/" + string.Join("/", path);
        var objects = sources.Select((s, i) => (Key: Name(s.Leaf.Identity, s.Leaf.Path), i)).ToDictionary(s => s.Key, s => s.i); var lines = new List<DrawingJudge.Line>(); var lengths = new SortedDictionary<LineClass, double>();
        double[] Points(Curve curve)
        {
            using var fine = curve is LineCurve or PolylineCurve ? null : curve.ToPolyline(0, 0, 0, 0, 0, mesh, 0, 0, true); curve = fine ?? curve;
            Point3d[] points = curve is PolylineCurve p ? [.. Enumerable.Range(0, p.PointCount).Select(p.Point)] : [curve.PointAtStart, curve.PointAtEnd];
            return [.. points.SelectMany(q => new[] { Along(x, q), Along(y, q), Along(z, q) })];
        }
        foreach (var piece in drawing.Items)
        {
            if (piece.DepthGeometry is not Curve curve) continue;
            var of = objects[Name(piece.SourceIdentity, piece.SourcePath)]; using var drawn = (Curve)piece.CopyGeometry();
            lengths[piece.Class] = lengths.GetValueOrDefault(piece.Class) + drawn.GetLength();
            // What lies far away is seen too.
            lines.Add(new(Points(curve), piece.Class switch { LineClass.Unresolved => DrawingJudge.Kind.Undecided, LineClass.Hidden => DrawingJudge.Kind.Hidden, _ => DrawingJudge.Kind.Visible }, of, sources[of].Leaf.Geometry.Value.Read(g => g is Curve)));
        }
        foreach (var region in drawing.Regions)
            foreach (var loop in region.Region.Loops)
            {
                lengths[LineClass.Cut] = lengths.GetValueOrDefault(LineClass.Cut) + loop.Curve.GetLength(); var p = Points(loop.Curve); for (var i = 2; i < p.Length; i += 3) p[i] = view.Cut;
                lines.Add(new(p, DrawingJudge.Kind.Cut, objects[Name(region.Region.SourceIds[0], region.SourcePath)]));
            }
        static int Output(LineClass kind) => kind switch { LineClass.Visible => 0, LineClass.Hidden => 1, LineClass.Beyond => 2, LineClass.FarClip => 3, LineClass.Cut => 4, LineClass.Ignored => 9, _ => 6 };
        double Given(int output) => component.Params.Output[output].VolatileData.AllData(true).Sum(g => g is GH_Curve { Value: { } c } ? c.GetLength() : 0);
        var given = component.Params.Output.SelectMany(o => o.VolatileData.AllData(true)).OfType<GH_Curve>().ToArray(); var useless = given.Count(g => !IsOfUse(g.Value));
        var verdict = new DrawingJudge([.. sources.Select((s, i) => new PlacedShape(shapes[keys[i]], s.Split.Place))], view, .5 * unit).Judge(lines, 50 * unit, unit);
        return FormattableString.Invariant($"judged in units of the model: {verdict}\n   lines drawn and handed out: {string.Join(", ", lengths.Select(l => FormattableString.Invariant($"{l.Key} {l.Value:F1} and {Given(Output(l.Key)):F1}")))}; {useless} of {given.Length} curves are invalid, without length or cannot be divided");
    }

    /// <summary>A bent curve that runs straight there and back is valid, but nothing can be done with it.</summary>
    private static bool IsOfUse(Curve? curve) => curve is { IsValid: true } && curve.GetLength() is > 0 and var length && curve.DivideByLength(length / 2, true) is { Length: > 0 };
}
