using M2DPlus.Core;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Rhino.Experimental.IntervalVisibility;
using M2DPlus.Rhino.Experimental.Shared;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.Geometry;
using Xunit;

namespace M2DPlus.Rhino.Tests;

/// <summary>Breps read for our own mesher, and what happens to those it cannot do.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class SurfaceMeshingRhinoTests(RhinoHost host)
{
    private const double Mesh = .1;

    /// <summary>Two arcs and a line in the XZ plane, clear of the Z axis.</summary>
    private static PolyCurve ArcProfile()
    {
        var curve = new PolyCurve();
        curve.Append(new Arc(new Point3d(10, 0, 0), new Point3d(16, 0, 5), new Point3d(12, 0, 11)));
        curve.Append(new Line(new Point3d(12, 0, 11), new Point3d(12, 0, 20)));
        curve.Append(new Arc(new Point3d(12, 0, 20), new Point3d(15, 0, 23), new Point3d(12, 0, 26)));
        return curve;
    }
    private static Brep Pipe(Plane plane, double radius) => new Cylinder(new Circle(plane, radius), 60).ToBrep(true, true);

    private static Brep Make(string shape)
    {
        switch (shape)
        {
            case "box": return Brep.CreateFromBox(new BoundingBox(Point3d.Origin, new Point3d(10, 20, 30)));
            case "cylinder": return Pipe(Plane.WorldXY, 10);
            case "cone": return new Cone(Plane.WorldXY, 30, 10).ToBrep(true);
            case "sphere": return new Sphere(new Point3d(3, 4, 5), 20).ToBrep();
            case "torus": return new Torus(Plane.WorldXY, 20, 5).ToRevSurface().ToBrep();
            case "revolution":
                using (var profile = ArcProfile()) return RevSurface.Create(profile, new Line(Point3d.Origin, new Point3d(0, 0, 1)), 0, 4).ToBrep();
            case "sum of arcs":
                using (var a = new ArcCurve(new Arc(new Point3d(0, 0, 0), new Point3d(20, 0, 8), new Point3d(40, 0, 0))))
                using (var b = new ArcCurve(new Arc(new Point3d(0, 0, 0), new Point3d(0, 15, 5), new Point3d(0, 30, 0))))
                    return SumSurface.Create(a, b).ToBrep();
            case "extrusion":
                var outline = new PolyCurve();
                outline.Append(new Line(new Point3d(0, 0, 0), new Point3d(30, 0, 0))); outline.Append(new Arc(new Point3d(30, 0, 0), new Point3d(40, 10, 0), new Point3d(30, 20, 0)));
                outline.Append(new Line(new Point3d(30, 20, 0), new Point3d(0, 20, 0))); outline.Append(new Line(new Point3d(0, 20, 0), new Point3d(0, 0, 0)));
                using (outline) using (var extrusion = Extrusion.Create(outline, 50, true)) return extrusion.ToBrep();
            case "loft":
                using (var low = new Circle(Plane.WorldXY, 20).ToNurbsCurve()) using (var high = new Ellipse(new Plane(new Point3d(5, 0, 40), Vector3d.ZAxis), 10, 25).ToNurbsCurve())
                    return Assert.Single(Brep.CreateFromLoft([low, high], Point3d.Unset, Point3d.Unset, LoftType.Normal, false));
            case "plane with holes":
                using (var side = new Rectangle3d(Plane.WorldXY, 100, 60).ToNurbsCurve()) using (var round = new ArcCurve(new Circle(new Point3d(30, 30, 0), 12)))
                using (var slot = new Rectangle3d(new Plane(new Point3d(60, 20, 0), Vector3d.ZAxis), 20, 15).ToNurbsCurve())
                    return Assert.Single(Brep.CreatePlanarBreps([side, round, slot], .001));
            case "closed with seam": // no caps: both sides of the one face are the same edge
                return new Cylinder(new Circle(Plane.WorldYZ, 15), 40).ToBrep(false, false);
            case "sphere cut aslant": // a trim that follows no side of a surface that runs by angle
                using (var ball = new Sphere(Point3d.Origin, 20).ToBrep())
                    return ball.Trim(new Plane(new Point3d(3, 2, 4), new Vector3d(1, 2, 3)), .0001).Single().CapPlanarHoles(.0001);
            case "two pipes":
                using (var one = Pipe(new Plane(new Point3d(0, 0, -30), Vector3d.ZAxis), 10)) using (var other = Pipe(new Plane(new Point3d(-30, 0, 0), Vector3d.XAxis), 7))
                    return Assert.Single(Brep.CreateBooleanUnion([one, other], .0001));
            default: throw new ArgumentOutOfRangeException(nameof(shape));
        }
    }

    [RhinoTheory]
    [InlineData("box")]
    [InlineData("cylinder")]
    [InlineData("cone")]
    [InlineData("sphere")]
    [InlineData("torus")]
    [InlineData("revolution")]
    [InlineData("sum of arcs")]
    [InlineData("extrusion")]
    [InlineData("loft")]
    [InlineData("plane with holes")]
    [InlineData("closed with seam")]
    [InlineData("sphere cut aslant")]
    [InlineData("two pipes")]
    public void WhatIsReadLiesWhereRhinoSaysAndTheBrepStaysAsItWas(string shape) => host.Run(() =>
    {
        using var brep = Make(shape); Assert.True(brep.IsValid); var before = GeometryFingerprint.Compute(brep);
        var body = BrepReader.Read(brep, Mesh, out var failure); Assert.Null(failure); Assert.NotNull(body);
        Assert.Equal(brep.Edges.Count, body.Edges.Length); Assert.Equal(brep.Faces.Count, body.Faces.Length);
        Assert.Equal(brep.Trims.Count, body.Faces.Sum(f => f.Loops.Sum(l => l.Length)));
        var (surface, trim, broken) = ReadBack.Compare(brep, body);
        Assert.Empty(broken); Assert.InRange(surface, 0, 1e-9); Assert.InRange(trim, 0, Mesh / 10);
        Assert.Equal(before, GeometryFingerprint.Compute(brep));
    });

    /// <summary>A square whose sides exist only in the parameters of its surface. There are no edges to take points from, but Rhino can mesh it.</summary>
    private static Brep WithoutEdges()
    {
        var brep = new Brep(); using var plane = new PlaneSurface(new Plane(new Point3d(40, 0, 0), Vector3d.ZAxis), new Interval(0, 10), new Interval(0, 10));
        var loop = brep.Loops.Add(BrepLoopType.Outer, brep.Faces.Add(brep.AddSurface(plane))); Point2d[] corners = [new(0, 0), new(10, 0), new(10, 10), new(0, 10)];
        IsoStatus[] sides = [IsoStatus.South, IsoStatus.East, IsoStatus.North, IsoStatus.West];
        for (var i = 0; i < 4; i++)
        {
            var trim = brep.Trims.Add(false, loop, brep.AddTrimCurve(new LineCurve(corners[i], corners[(i + 1) % 4])));
            trim.IsoStatus = sides[i]; trim.TrimType = BrepTrimType.Boundary; trim.SetTolerances(0, 0);
        }
        return brep;
    }

    private static Brep Sheet(double x) { using var plane = new PlaneSurface(Plane.WorldXY, new Interval(x, x + 10), new Interval(0, 10)); return plane.ToBrep(); }

    [RhinoFact] public void EdgeTolerancesAreReadAndLoopsThatBoundNothingAreNot() => host.Run(() =>
    {
        // Two sheets joined over a gap of 0.3 share a loose edge. An edge added by hand has no tolerance, and a loose curve on a face bounds nothing.
        using var left = Sheet(0); using var right = Sheet(10.3); using var pair = Brep.JoinBreps([left, right], 1).Single();
        pair.Edges.Add(pair.Vertices[0], pair.Vertices[1], pair.AddEdgeCurve(new LineCurve(pair.Vertices[0].Location, pair.Vertices[1].Location)), RhinoMath.UnsetValue);
        pair.Loops.Add(BrepLoopType.CurveOnSurface, pair.Faces[0]); Assert.Equal(2, pair.Faces[0].Loops.Count);
        Assert.Equal(RhinoMath.UnsetValue, pair.Edges[^1].Tolerance); Assert.Contains(pair.Edges, e => e.Tolerance > .1);
        var body = BrepReader.Read(pair, Mesh, out var failure); Assert.Null(failure); Assert.NotNull(body);
        Assert.Equal(pair.Edges.Select(e => Math.Max(0, e.Tolerance)), body.Edges.Select(e => e.Tolerance)); Assert.Single(body.Faces[0].Loops);
    });

    [RhinoFact] public void ABodyThatCannotBeReadSaysWhy() => host.Run(() =>
    {
        using var brep = WithoutEdges(); Assert.Null(BrepReader.Read(brep, Mesh, out var failure)); Assert.Equal("a trim has no edge", failure);
        using var empty = new Brep(); using var plane = new PlaneSurface(Plane.WorldXY, new Interval(0, 1), new Interval(0, 1)); empty.Faces.Add(empty.AddSurface(plane));
        Assert.Null(BrepReader.Read(empty, Mesh, out failure)); Assert.Equal("a face has no boundary", failure);
    });

    private static ViewDrawing Draw(PreparedScene scene, string engine, NativeSettings settings)
    {
        var view = ViewRequest.Parse("SW");
        view = view with { Settings = Settings.Resolve([new("mesher", view.Name, view.Kind, false, scene.Bounds.Diagonal.Length, scene.Tolerance, null)],
            [[$"visibility={engine}\nhidden=on"]], DocumentUnits.Millimetres).Views[0] };
        return NativeDrawing.SolveBorrowedAsync(scene, new(scene.Revision, "mesher", engine, 1), [view], settings, default, null).GetAwaiter().GetResult().Views.Single();
    }
    private static string[] Lines(ViewDrawing drawing) => [.. drawing.Items.Select(p => p.Class + " " + p.SourceIdentity + " " + p.GeometricKey)];

    /// <summary>One body that cannot be read and one that our mesher refuses, between others.</summary>
    [RhinoFact] public void WhatOurMesherCannotDoGoesToRhinosAndInfoCountsItAlsoWhenItIsKept() => host.Run(() =>
    {
        using var doc = RhinoDoc.CreateHeadless(null); doc.ModelUnitSystem = UnitSystem.Millimeters; doc.ModelAbsoluteTolerance = .01;
        using var box = Make("box"); using var bad = WithoutEdges(); using var ball = Make("sphere"); ball.Translate(0, 60, 0);
        using var warped = NurbsSurface.CreateFromCorners(new(0, -40, 0), new(20, -40, 5), new(20, -20, 0), new(0, -20, 5)); warped.IncreaseDegreeU(4); warped.IncreaseDegreeV(4);
        using var high = warped.ToBrep(); Assert.NotNull(BrepReader.Read(high, Mesh, out _));
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(box, [], "box"), new(bad, [], "bad"), new(high, [], "high"), new(ball, [], "ball")]);
        var bodies = ShapeReader.Read([.. scene.Value.TransportLeaves.OrderBy(l => l.Identity, StringComparer.Ordinal).Select(l => (new ShapeReader.Key(l.Key, Affine.Identity, Mesh, .01), l))], default);
        var shapes = ShapeReader.Mesh(bodies, Mesh, .01, new(), (_, _) => { }); Assert.Equal([true, false, false, true], shapes.Select(s => s.ByRhino)); Assert.Equal([1, 1, 6, 1], shapes.Select(s => s.Shape.Faces.Length)); // bad, ball, box, high
        var worker = new NativeSettings { IsWorker = true, Scheduler = new(6 * WorkerMemoryPolicy.GiB) };
        foreach (var changed in new[] { 4, 0 })
        { using var drawing = Draw(scene.Value, IntervalPolicy.Key, worker); Assert.True(drawing.IntervalRan, drawing.Info); Assert.Contains($"changed={changed};", drawing.Info); Assert.Contains("Rhino's mesher did 2 of 4 ", drawing.Info); }
    });

    /// <summary>M2D+ and Raster share Rhino's mesher, but not its limit on a facet's proportions: Raster draws pipes worse without it.</summary>
    [RhinoFact] public void OnlyM2DPlusAsksRhinoForLongFacets() => host.Run(() =>
    {
        using var pipe = new Cylinder(new Circle(Plane.WorldXY, 10), 10_000).ToBrep(true, true);
        int Count(bool longFacets) { var meshes = ProjectionBatch.Meshes(pipe, Mesh, Mesh, longFacets, default); try { return meshes.Sum(m => m.Mesh.Faces.Count); } finally { foreach (var (mesh, _) in meshes) mesh.Dispose(); } }
        Assert.InRange(Count(true), 50, 500); Assert.True(Count(false) > 2000);
    });

    [RhinoFact] public void EveryRouteDrawsTheSameAndRasterNeverUsesOurMesher() => host.Run(() =>
    {
        using var doc = RhinoDoc.CreateHeadless(null); doc.ModelUnitSystem = UnitSystem.Millimeters; doc.ModelAbsoluteTolerance = .001;
        using var pipes = Make("two pipes"); using var turned = Make("revolution"); using var cache = new SceneCache();
        using var far = new Cylinder(new Circle(new Plane(new Point3d(200, 0, 0), Vector3d.YAxis), 10), 10_000).ToBrep(true, true);
        using var scene = BaselineTests.Capture(doc, cache, [new(pipes, [], "pipes"), new(turned, [], "turned"), new(far, [], "far")]);
        var worker = new NativeSettings { IsWorker = true, Scheduler = new(6 * WorkerMemoryPolicy.GiB) };
        using var isolated = Draw(scene.Value, IntervalPolicy.Key, worker); using var inside = Draw(scene.Value, IntervalPolicy.Key, worker with { IsWorker = false });
        Assert.True(isolated.IntervalRan, isolated.Info); Assert.True(inside.IntervalRan, inside.Info); Assert.Equal(Lines(isolated), Lines(inside));
        using var raster = Draw(scene.Value, "raster", worker); Assert.True(raster.RasterRan, raster.Info); Assert.True(raster.RasterTriangles > 2000, $"{raster.RasterTriangles} triangles: the long pipe has no rings");
    });
}
