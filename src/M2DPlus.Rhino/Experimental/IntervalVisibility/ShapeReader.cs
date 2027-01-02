using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.SurfaceMeshing;
using M2DPlus.Rhino.Experimental.Shared;
using M2DPlus.Rhino.Services;
using Rhino.Geometry;
using Point = Rhino.Geometry.Point;
using MeshObject = Rhino.Geometry.Mesh;

namespace M2DPlus.Rhino.Experimental.IntervalVisibility;

/// <summary>Turns the objects of a scene into plain numbers. Rhino is asked only to read them. What our mesher refuses, Rhino's does.</summary>
internal static class ShapeReader
{
    /// <summary>One shape serves every place a block puts it.</summary>
    /// <param name="Definition">The stable name of the object and the fingerprint of its content.</param>
    /// <param name="Form">What of its placement changes the shape: a scale, or all of it when that is uneven.</param>
    internal readonly record struct Key(string Definition, Affine Form, double Mesh, double Angle);

    /// <param name="Data">Null when it cannot be read as plain numbers.</param>
    /// <param name="Exact">Makes the shape of a mesh object or a point, which need no mesher.</param>
    internal sealed record Body(Key Key, SceneLeaf Leaf, BodyData? Data, bool Valid, Func<ObjectShape>? Exact = null);

    /// <param name="Valid">By Rhino's own check.</param>
    /// <param name="ByRhino">Our mesher refused it.</param>
    internal sealed record Known(ObjectShape Shape, bool Valid, bool ByRhino);

    /// <summary>Splits a placement into what changes the shape, and where it then is.</summary>
    internal static (Affine Form, Affine Place) Split(Transform t)
    {
        var whole = new Affine(t.M00, t.M01, t.M02, t.M03, t.M10, t.M11, t.M12, t.M13, t.M20, t.M21, t.M22, t.M23);
        if (PreparedScene.Scale(t) is not { } scale) return (whole, Affine.Identity);
        return scale == 1 ? (Affine.Identity, whole) : (Scaled(scale), whole.After(Scaled(1 / scale)));
    }
    private static Affine Scaled(double s) => new(s, 0, 0, 0, 0, s, 0, 0, 0, 0, s, 0);
    private static Transform Form(in Affine a)
    {
        var t = Transform.Identity;
        (t.M00, t.M01, t.M02, t.M03) = (a.Xx, a.Xy, a.Xz, a.X); (t.M10, t.M11, t.M12, t.M13) = (a.Yx, a.Yy, a.Yz, a.Y); (t.M20, t.M21, t.M22, t.M23) = (a.Zx, a.Zy, a.Zz, a.Z);
        return t;
    }

    /// <summary>One after another on one thread: the same Brep on two threads takes Rhino down.</summary>
    internal static Body[] Read(IReadOnlyList<(Key Key, SceneLeaf Leaf)> wanted, CancellationToken token)
    {
        var bodies = new Body[wanted.Count];
        for (var i = 0; i < bodies.Length; i++)
        {
            token.ThrowIfCancellationRequested(); var (key, leaf) = wanted[i]; var size = Math.Cbrt(Math.Abs(key.Form.Determinant));
            bodies[i] = leaf.Geometry.Value.Read(g => g switch
            {
                MeshObject or Point => new Body(key, leaf, null, g.IsValid, Exact(g, key)),
                Brep brep => new(key, leaf, BrepReader.Read(brep, key.Mesh / size, out _), g.IsValid),
                _ => new(key, leaf, BrepReader.Read((Curve)g, out _), g.IsValid)
            });
            if (bodies[i].Data is { } data && key.Form != Affine.Identity) bodies[i] = bodies[i] with { Data = key.Form.Moved(data) };
        }
        return bodies;
    }

    private static Func<ObjectShape> Exact(GeometryBase geometry, Key key)
    {
        var mesh = geometry as MeshObject; var points = mesh?.Vertices.ToPoint3dArray() ?? [((Point)geometry).Location]; var faces = mesh?.Faces.ToIntArray(false);
        return () =>
        {
            var form = Form(key.Form); var numbers = new double[3 * points.Length]; var triangles = new List<int>();
            for (var i = 0; i < points.Length; i++) { var p = points[i]; p.Transform(form); (numbers[3 * i], numbers[3 * i + 1], numbers[3 * i + 2]) = (p.X, p.Y, p.Z); }
            if (faces is null) return ObjectShape.Of(numbers[0], numbers[1], numbers[2]);
            for (var i = 0; i < faces.Length; i += 4) { triangles.AddRange([faces[i], faces[i + 1], faces[i + 2]]); if (faces[i + 3] != faces[i + 2]) triangles.AddRange([faces[i], faces[i + 2], faces[i + 3]]); }
            return ObjectShape.Of(numbers, [.. triangles], key.Angle);
        };
    }

    /// <param name="counted">Told the triangles of each body before they are made into a shape. What it throws stops the work.</param>
    internal static Known[] Mesh(Body[] bodies, double mesh, double angle, ParallelOptions options, Action<Key, long> counted)
    {
        var known = new Known[bodies.Length];
        // A curve has no faces to follow, so its points may be as close as those of a line have to be.
        foreach (var curves in new[] { false, true })
        {
            var at = Enumerable.Range(0, bodies.Length).Where(i => bodies[i].Data is { } b && b.Faces.Length == 0 == curves).ToArray();
            var meshes = BodyMesher.Mesh([.. at.Select(i => bodies[i].Data!)], curves ? IntervalPolicy.LineTolerance(mesh) : mesh, options, (k, count) => counted(bodies[at[k]].Key, count));
            Parallel.For(0, at.Length, options, k => { if (meshes[k].Failure is null) known[at[k]] = new(ObjectShape.Of(bodies[at[k]].Data!, meshes[k], angle), bodies[at[k]].Valid, false); });
        }
        Parallel.For(0, bodies.Length, options, i => { if (bodies[i].Exact is { } make) { known[i] = new(make(), bodies[i].Valid, false); counted(bodies[i].Key, known[i].Shape.Triangles); } });
        for (var i = 0; i < bodies.Length; i++)
            if (known[i] is null) { var shape = ByRhino(bodies[i].Leaf, bodies[i].Key, options.CancellationToken); counted(bodies[i].Key, shape.Triangles); known[i] = new(shape, bodies[i].Valid, true); }
        return known;
    }

    private static ObjectShape ByRhino(SceneLeaf leaf, Key key, CancellationToken token)
    {
        using var geometry = PreparedScene.Place(leaf, Form(key.Form)); var (mesh, angle, line) = (key.Mesh, key.Angle, IntervalPolicy.LineTolerance(key.Mesh));
        if (geometry is not Brep brep) { var (points, curve) = Edge((Curve)geometry); return ObjectShape.Of([], [(points, curve, EdgeKind.Sharp, -1, -1, 0)], false); }
        var faces = brep.Faces.Select(_ => (Points: new List<double>(), Triangles: new List<int>())).ToArray();
        var meshes = ProjectionBatch.Meshes(brep, mesh, mesh, longFacets: true, token);
        try
        {
            foreach (var (part, f) in meshes)
            {
                var first = faces[f].Points.Count / 3;
                foreach (var p in part.Vertices.ToPoint3dArray()) faces[f].Points.AddRange([p.X, p.Y, p.Z]);
                faces[f].Triangles.AddRange(part.Faces.ToIntArray(true).Select(i => first + i));
            }
        }
        finally { foreach (var (part, _) in meshes) part.Dispose(); }
        return ObjectShape.Of([.. faces.Select((f, i) => (f.Points.ToArray(), f.Triangles.ToArray(), !brep.Faces[i].IsPlanar(line)))],
            [.. brep.Edges.Select(e =>
            {
                var (points, curve) = Edge(e); var sides = e.AdjacentFaces();
                var kind = sides.Length != 2 ? EdgeKind.Sharp : sides[0] == sides[1] ? EdgeKind.Seam : e.IsSmoothManifoldEdge(angle) ? EdgeKind.Smooth : EdgeKind.Sharp;
                return (points, (CurveData?)curve, kind, sides.Length > 0 ? sides[0] : -1, sides.Length > 1 ? sides[1] : -1, mesh * 1.1 + line + Math.Clamp(e.Tolerance, 0, 10 * mesh));
            })], brep.IsSolid);

        (EdgePoints, CurveData) Edge(Curve c) { using var nurbs = c.ToNurbsCurve() ?? throw new InvalidOperationException("a curve has no NURBS form"); return (Sampled(nurbs, line), BrepReader.Curve(nurbs, 3)); }
    }

    /// <summary>Compared with the curve at equal parameters, not by distance, so that a fraction of a side is also that fraction of its parameters.</summary>
    private static EdgePoints Sampled(NurbsCurve curve, double within)
    {
        var at = new List<double>(); var points = new List<double>(); var knots = curve.Knots; var from = curve.Domain.Min; var start = curve.PointAt(from); Add(from, start);
        for (var k = curve.Degree; k <= knots.Count - curve.Degree; k++)
        {
            var to = knots[k]; if (!(to > from)) continue;
            var end = curve.PointAt(to); if (curve.Degree > 1 || curve.IsRational) Split(from, start, to, end, 16);
            Add(to, end); from = to; start = end;
        }
        return new([.. at], [.. points]);

        void Add(double t, Point3d p) { at.Add(t); points.AddRange([p.X, p.Y, p.Z]); }
        void Split(double t0, Point3d p0, double t1, Point3d p1, int depth)
        {
            bool Near(double f) => curve.PointAt(t0 + (t1 - t0) * f).DistanceTo(p0 + (p1 - p0) * f) <= within;
            if (depth == 0 || Near(.5) && Near(.25) && Near(.75)) return;
            var middle = (t0 + t1) / 2; var p = curve.PointAt(middle);
            Split(t0, p0, middle, p, depth - 1); Add(middle, p); Split(middle, p, t1, p1, depth - 1);
        }
    }
}
