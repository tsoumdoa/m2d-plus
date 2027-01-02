using System.Diagnostics;
using M2DPlus.Core;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.SurfaceMeshing;
using Rhino.Geometry;

/// <summary>Rhino's outlines, for the comparison with our own in <c>tools/mesh-lab</c>. See the bench README.</summary>
internal static class OutlineExport
{
    // The last one looks up from below, along nothing in particular.
    private static readonly (string Name, Vector3d Direction)[] Views =
        [("jh-iso", new(-11200, 13400, -2300)), ("Top", new(0, 0, -1)), ("Front", new(0, 1, 0)), ("Right", new(-1, 0, 0)), ("below", new(4, 7, 6))];

    /// <summary><c>outline-export resolver label bodies-file new-file</c></summary>
    internal static void Run(string[] args)
    {
        string bodiesPath = Path.GetFullPath(args[3]), path = Path.GetFullPath(args[4]);
        MeshCheck.WithScene(args[2], (scene, _, scale) =>
        {
            Brep[] all = [.. scene.Prepare(default).Select(p => p.Geometry).OfType<Brep>()]; var bodies = MeshCheck.Read(all, IntervalPolicy.MeshMillimetres / scale);
            // The same bodies in the same order, to the last bit.
            BodyFile.Write(path + ".part", scale, [.. bodies.OfType<BodyData>()]);
            if (!File.ReadAllBytes(path + ".part").AsSpan().SequenceEqual(File.ReadAllBytes(bodiesPath))) throw new InvalidDataException("The model has other bodies than " + bodiesPath);
            var breps = all.Where((_, i) => bodies[i] is not null).ToArray();
            // As the component draws, and one body after another as inside Rhino.
            double tolerance = TolerancePolicy.DefaultForUnitScale(scene.Tolerance, scale / 1000), angle = scene.AngleTolerance;
            var views = new List<OutlineFile.View>();
            foreach (var (name, direction) in Views)
            {
                direction.Unitize(); var clock = Stopwatch.StartNew(); double asking = 0;
                var lines = breps.Select(brep =>
                {
                    clock.Restart(); var found = Silhouette.Compute(brep, SilhouetteType.Tangent, direction, tolerance, angle) ?? []; asking += clock.Elapsed.TotalSeconds;
                    return found.Where(s => s.Curve is not null).Select(s => new OutlineFile.Line(s.SilhouetteType.ToString(), s.GeometryComponentIndex.ComponentIndexType.ToString(), s.GeometryComponentIndex.Index, Data(s.Curve))).ToArray();
                }).ToArray();
                views.Add(new(name, [direction.X, direction.Y, direction.Z], lines));
                Console.WriteLine(FormattableString.Invariant($"{name}: {lines.Sum(l => l.Length)} outlines in {asking:F3} s; {string.Join(", ", lines.SelectMany(l => l).GroupBy(l => l.Type + " on " + l.Component).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key}"))}"));
            }
            OutlineFile.Write(path + ".part", tolerance, angle, views);
            File.Move(path + ".part", path, true);
            Console.WriteLine(FormattableString.Invariant($"wrote {path}: {new FileInfo(path).Length / 1048576.0:F1} MiB, tolerance {tolerance * scale} mm, angle {angle}"));
        });
    }

    private static CurveData Data(Curve curve)
    {
        using var nurbs = curve.ToNurbsCurve() ?? throw new InvalidOperationException("An outline has no NURBS form");
        return new(3, nurbs.Degree, [.. nurbs.Knots], [.. Enumerable.Range(0, nurbs.Points.Count).SelectMany(i => nurbs.Points.GetPoint(i, out Point4d p) ? new[] { p.X, p.Y, p.Z, p.W } : throw new InvalidOperationException("An outline has no control points"))]);
    }
}
