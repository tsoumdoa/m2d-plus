using M2DPlus.Core;
using M2DPlus.Core.Experimental;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Core.Experimental.SurfaceMeshing;
using M2DPlus.Rhino.Experimental.IntervalVisibility;
using M2DPlus.Rhino.Experimental.Shared;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.Geometry;
using Xunit;

namespace M2DPlus.Rhino.Tests;

/// <summary>The M2D+ route in Rhino.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class IntervalVisibilityRhinoTests(RhinoHost host)
{
    private static NativeSettings Worker => new() { IsWorker = true, Scheduler = new(6 * WorkerMemoryPolicy.GiB) };
    internal static ViewRequest View(PreparedScene scene, object source, string engine = IntervalPolicy.Key, string extra = "")
    {
        var v = ViewRequest.Parse(source);
        return v with { Settings = Settings.Resolve([new("interval-test", v.Name, v.Kind, v.Cut is not null,
            scene.Bounds.Diagonal.Length, scene.Tolerance, v.Cut?.SourceDepth)],
            [[$"visibility={engine}\nhidden=on\nbeyond=off\nfarclip=none\n{extra}"]], DocumentUnits.Millimetres).Views[0] };
    }
    private static DrawingBatch Solve(PreparedScene scene, ViewRequest view, NativeSettings? settings = null) =>
        NativeDrawing.SolveBorrowedAsync(scene, new(scene.Revision, "interval-test", "settings", 1), [view], settings ?? Worker, default, null).GetAwaiter().GetResult();
    private static ViewDrawing Draw(double tolerance, string view, params (string Name, GeometryBase Geometry)[] objects)
    {
        using var doc = Document(tolerance); using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, objects.Select(o => new CaptureInput(o.Geometry, [], o.Name)));
        var drawing = Solve(scene.Value, View(scene.Value, view)).Views[0]; Assert.True(drawing.IntervalRan, drawing.Info); return drawing;
    }
    private static string Said(ViewDrawing drawing, string key) => drawing.Diagnostics.SelectMany(d => d.Split("; ")).Single(d => d.StartsWith(key, StringComparison.Ordinal));
    private static double Length(ViewDrawing drawing, string identity, LineClass kind) => drawing.Items
        .Where(p => p.SourceIdentity == identity && p.Class == kind).Sum(p => { using var g = p.CopyGeometry(); return g is Curve c ? c.GetLength() : 0; });
    internal static string[] Lines(ViewDrawing drawing) => drawing.Items.Select(p => p.Class + " " + p.SourceIdentity + " " + p.GeometricKey).ToArray();
    internal static RhinoDoc Document(double tolerance = .001)
    {
        var doc = RhinoDoc.CreateHeadless(null); doc.ModelUnitSystem = UnitSystem.Millimeters; doc.ModelAbsoluteTolerance = tolerance; return doc;
    }
    internal static Brep Cube() => Brep.CreateFromBox(new BoundingBox(Point3d.Origin, new Point3d(10, 10, 10)));
    internal static string WorkerDirectory => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/M2DPlus.Worker/bin/Debug/net" + Environment.Version.Major + ".0-windows"));

    [RhinoTheory]
    [InlineData("brep_box", "Top")]
    [InlineData("brep_box", "SW")]
    [InlineData("brep_curved_sphere", "SW")]
    [InlineData("chs_hollow", "SW")]
    [InlineData("brep_trimmed_planar_annulus", "SW")]
    [InlineData("mesh_closed_quad", "Top")]
    [InlineData("mesh_open_quad", "SW")]
    [InlineData("block_nested_mirrored", "SW")]
    [InlineData("subd_rounded_cube", "SW")]
    public void FixturesUseNoHldRoundTripAndRepeatExactly(string fixture, string direction) => host.Run(() =>
    {
        using var doc = RhinoDoc.OpenHeadless(Path.Combine(AppContext.BaseDirectory, "fixtures", fixture + ".3dm"));
        Assert.NotNull(doc); using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache);
        var before = NativeDrawing.HldCalls; var view = View(scene.Value, direction);
        using var batch = Solve(scene.Value, view); var drawing = Assert.Single(batch.Views);
        Assert.Null(drawing.Error); Assert.True(drawing.IntervalRan, drawing.Info); Assert.False(drawing.RasterRan);
        Assert.Equal(before, NativeDrawing.HldCalls); Assert.Equal(0, drawing.NativeCalls); Assert.NotEmpty(drawing.Items);
        Assert.Contains(IntervalPolicy.Name, drawing.EngineSummary); Assert.Contains("curved faces approximated", drawing.Info);
        Assert.All(drawing.Items, p => Assert.NotNull(p.DepthGeometry));
        Assert.Contains(ViewNotices.For(drawing), n => n.Level == NoticeLevel.Remark && n.Text.Contains(IntervalPolicy.Label + " engine: experimental"));
        Assert.Equal(7, WorkerCodec.Schema); // No new stored member: the report carries the engine.
        using var restored = WorkerCodec.RestoreDrawing(WorkerCodec.CaptureDrawing(drawing));
        Assert.True(restored.IntervalRan); Assert.Equal(WorkerCodec.CaptureDrawing(drawing), WorkerCodec.CaptureDrawing(restored));
        using var again = Solve(scene.Value, view);
        Assert.Equal(WorkerCodec.CaptureDrawing(drawing, stable: true), WorkerCodec.CaptureDrawing(again.Views[0], stable: true));
        // Neither the thread count nor where it runs may change a line.
        using var single = Solve(scene.Value, view, Worker with { MultipleThreads = false }); Assert.False(single.Views[0].MultipleThreads);
        using var local = Solve(scene.Value, view, Worker with { IsWorker = false });
        Assert.Equal(Lines(drawing), Lines(single.Views[0])); Assert.Equal(Lines(drawing), Lines(local.Views[0]));
    });

    [RhinoFact] public void DefaultHldKeysAndOutputAreUnchangedAroundAnM2DPlusRun() => host.Run(() =>
    {
        using var doc = Document(); using var body = Cube(); using var ball = new Sphere(new Point3d(5, 5, 16), 4).ToBrep();
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "body"), new(ball, [], "ball")]);
        var plain = View(scene.Value, "SW", "hld"); var key = ViewReuseKey.Create(scene.Value, plain, Worker); var revision = scene.Value.Revision;
        using var first = Solve(scene.Value, plain);
        using var own = Solve(scene.Value, View(scene.Value, "SW")); Assert.True(own.Views[0].IntervalRan, own.Views[0].Info);
        var kept = scene.Value.KeptDrawings!; Assert.True(kept.Bytes > 0);
        using var second = Solve(scene.Value, plain);
        Assert.NotSame(kept, scene.Value.KeptDrawings); // HLD needs the memory
        Assert.Equal(1, second.Views[0].NativeCalls); Assert.False(second.Views[0].IntervalRan);
        Assert.Equal("Rhino HLD", second.Views[0].Report.Route); Assert.Equal("Rhino HLD; visibility not certified", second.Views[0].Report.ValidationDomain);
        HldFixtureComparison.Equal(first.Views[0], second.Views[0]);
        Assert.DoesNotContain(second.Views[0].Diagnostics, d => d.StartsWith(IntervalPolicy.Label, StringComparison.Ordinal));
        Assert.Equal(revision, scene.Value.Revision); Assert.Equal(key, ViewReuseKey.Create(scene.Value, plain, Worker));
        Assert.NotEqual(key, ViewReuseKey.Create(scene.Value, View(scene.Value, "SW"), Worker));
        Assert.NotEqual(ViewReuseKey.Create(scene.Value, View(scene.Value, "SW", "raster"), Worker), ViewReuseKey.Create(scene.Value, View(scene.Value, "SW"), Worker));
    });

    [RhinoFact] public void WiresAndPointsUseTheirOwnDepthAndRespectHiddenOff() => host.Run(() =>
    {
        using var doc = Document(); using var box = Cube();
        using var buried = new LineCurve(new Point3d(1, 3, 9.7), new Point3d(9, 3, 9.7));
        using var front = new LineCurve(new Point3d(1, 5, 10.3), new Point3d(9, 5, 10.3));
        using var cross = new LineCurve(new Point3d(-1, 7, 5), new Point3d(11, 7, 5));
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache,
            [new(box, [], "body"), new(buried, [], "buried"), new(front, [], "front"), new(cross, [], "cross"),
             new(new Point3d(5, 5, 9.7), [], "hidden-point"), new(new Point3d(5, 5, 10.3), [], "front-point")]);
        using var batch = Solve(scene.Value, View(scene.Value, "Top")); var drawing = batch.Views[0]; Assert.True(drawing.IntervalRan, drawing.Info);
        Assert.Equal(8, Length(drawing, "buried", LineClass.Hidden), 3); Assert.Equal(0, Length(drawing, "buried", LineClass.Visible));
        Assert.Equal(8, Length(drawing, "front", LineClass.Visible), 3); Assert.Equal(2, Length(drawing, "cross", LineClass.Visible), 2);
        Assert.Equal(1, drawing.HiddenPoints);
        Assert.DoesNotContain(drawing.Items, p => p.SourceIdentity == "hidden-point"); Assert.Contains(drawing.Items, p => p.SourceIdentity == "front-point");
        using var off = Solve(scene.Value, View(scene.Value, "Top", extra: "hidden=off"));
        Assert.DoesNotContain(off.Views[0].Items, p => p.Class == LineClass.Hidden);
        Assert.Equal(Length(drawing, "cross", LineClass.Visible), Length(off.Views[0], "cross", LineClass.Visible), 6);
    });

    [RhinoFact] public void TangentsAndSeamsAreDrawnOnlyWhenAskedFor() => host.Run(() =>
    {
        using var doc = Document(); using var body = new Cylinder(new Circle(Plane.WorldXY, 10), 30).ToBrep(true, true);
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "cylinder")]);
        int Count(string extra) { using var batch = Solve(scene.Value, View(scene.Value, new Vector3d(1, 1, -1), extra: extra)); Assert.True(batch.Views[0].IntervalRan); return batch.Views[0].Items.Count; }
        var plain = Count(""); Assert.True(Count("seams=on") > plain); Assert.Equal(plain, Count("tangents=on"));
    });

    /// <summary>Looking down at 45 degrees into a hole of radius 20 through a plate 20 thick. A point of the lower rim is seen when,
    /// carried 20 towards the viewer, it is still inside the circle: sin(angle) above 1/2, a third of the rim in one piece. The rim's
    /// own wall lies within the mesh error of it, which is what used to hide such lines.</summary>
    [RhinoFact] public void ARoundHoleShowsExactlyTheThirdOfItsLowerRimThatIsInSight() => host.Run(() =>
    {
        using var doc = Document(.1);
        using var whole = Brep.CreateFromBox(new BoundingBox(new Point3d(-50, -50, 0), new Point3d(50, 50, 20)));
        using var drill = new Cylinder(new Circle(new Plane(new Point3d(0, 0, -5), Vector3d.ZAxis), 20), 30).ToBrep(true, true);
        using var body = Assert.Single(Brep.CreateBooleanDifference(whole, drill, .001)); Assert.True(body.IsValid);
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "plate")]);
        using var batch = Solve(scene.Value, View(scene.Value, new Vector3d(0, 1, -1))); var drawing = batch.Views[0]; Assert.True(drawing.IntervalRan, drawing.Info);
        // Coincident lines may be drawn twice, so this asks which part of the rim is covered, in how many stretches.
        double Rim(double z, LineClass kind, out int stretches)
        {
            const int n = 3600; var curves = drawing.Items.Where(p => p.Class == kind).Select(p => p.DepthGeometry).OfType<Curve>().ToArray();
            var on = Enumerable.Range(0, n).Select(i => { var a = 2 * Math.PI * (i + .5) / n; var at = new Point3d(20 * Math.Cos(a), 20 * Math.Sin(a), z); return curves.Any(c => c.ClosestPoint(at, out _, .01)); }).ToArray();
            stretches = Enumerable.Range(0, n).Count(i => on[i] && !on[(i + n - 1) % n]); return on.Count(x => x) * 40 * Math.PI / n;
        }
        Assert.Equal(40 * Math.PI, Rim(20, LineClass.Visible, out _), 3); Assert.Equal(0, Rim(20, LineClass.Hidden, out _));
        Assert.InRange(Rim(0, LineClass.Visible, out var pieces), 40 * Math.PI / 3 - .5, 40 * Math.PI / 3 + .5); Assert.Equal(1, pieces);
        Assert.InRange(Rim(0, LineClass.Hidden, out pieces), 80 * Math.PI / 3 - .5, 80 * Math.PI / 3 + .5); Assert.Equal(1, pieces);
    });

    [RhinoFact] public void OutlinesAreNeverHiddenByTheRoundFaceTheyBelongTo() => host.Run(() =>
    {
        using var doc = Document(.1);
        foreach (var offset in new[] { 0d, 1_000_000d })
        {
            var at = new Point3d(offset, offset, offset);
            using var ball = new Sphere(at, 500).ToBrep();
            using var pipe = new Cylinder(new Circle(new Plane(at + new Vector3d(3000, 0, 0), new Vector3d(1, .3, .2)), 50), 1200).ToBrep(true, true);
            using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(ball, [], "ball"), new(pipe, [], "pipe")]);
            using var batch = Solve(scene.Value, View(scene.Value, "Top")); var drawing = batch.Views[0]; Assert.True(drawing.IntervalRan, drawing.Info);
            Assert.DoesNotContain(drawing.Items, p => p.Profile && p.Class == LineClass.Hidden);
            Assert.Single(drawing.Items, p => p.SourceIdentity == "ball"); // one circle, not pieces with hairline gaps
            Assert.Equal(1000 * Math.PI, Length(drawing, "ball", LineClass.Visible), 1e-6); // a true circle
        }
    });

    [RhinoFact] public void SectionsCropCutOnlyAndGlassKeepTheirOrdinaryContracts() => host.Run(() =>
    {
        using var doc = Document(); using var body = Cube();
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "body")]);
        var box = new Box(Plane.WorldXY, new Interval(-1, 11), new Interval(-1, 11), new Interval(1, 5));
        var view = View(scene.Value, box, extra: "farclip=line"); var before = NativeDrawing.HldCalls;
        using var batch = Solve(scene.Value, view); var drawing = batch.Views[0]; Assert.Null(drawing.Error); Assert.True(drawing.IntervalRan, drawing.Info);
        Assert.Equal(IntervalPolicy.Name, drawing.Report.Route);
        Assert.Equal(before, NativeDrawing.HldCalls); Assert.Equal(100, drawing.Regions.Sum(r => r.Region.Area), 3);
        Assert.All(drawing.Items, p => { using var g = p.CopyGeometry(); Assert.All(g.GetBoundingBox(true).GetCorners(), q => Assert.True(NativeDrawing.Inside(q, drawing.Frame, .002))); });
        using var sections = Solve(scene.Value, View(scene.Value, box, extra: "farclip=line\ncutonly=on"));
        Assert.True(sections.Views[0].IntervalRan); Assert.Equal(before, NativeDrawing.HldCalls); Assert.Empty(sections.Views[0].Items);
        Assert.Equal(drawing.Regions.Count, sections.Views[0].Regions.Count);
        using var clear = Solve(scene.Value, View(scene.Value, "SW", extra: "glass=clear")); Assert.True(clear.Views[0].IntervalRan, clear.Views[0].Info);
        using var presented = DrawingPresentation.Apply(batch, new("s", "v", "f", 1), [view], [Plane.WorldYZ]);
        Assert.True(presented.Views[0].IntervalRan);
        Assert.NotEmpty(DrawingBake.Bake(doc, Guid.NewGuid(), [new BakeDrawing(presented.Views[0], "interval-test")]).Added);
    });

    [RhinoFact] public void RefusalAndFailureSendTheWholeViewToHldAndCriticalFailuresEscape() => host.Run(() =>
    {
        using var doc = Document(); using var body = Cube();
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "body")]);
        var view = View(scene.Value, "SW");
        // Enough for HLD, but no triangles were reserved: refused before any allocation.
        using var refused = Solve(scene.Value, view, Worker with { Scheduler = new(scene.Value.Cost.Estimate(1)) }); var plain = refused.Views[0];
        Assert.Equal(1, plain.NativeCalls); Assert.False(plain.IntervalRan); Assert.Equal("Rhino HLD", plain.Report.Route); Assert.NotEmpty(plain.Items);
        Assert.Contains(plain.Diagnostics, d => d.StartsWith(IntervalPolicy.Label + " engine:") && d.Contains("memory admission") && d.Contains("whole view"));
        using var failed = Solve(scene.Value, view, Worker with { MeshEngineStarting = () => throw new InvalidOperationException("injected ordinary failure") });
        Assert.Equal(1, failed.Views[0].NativeCalls); Assert.False(failed.Views[0].IntervalRan); Assert.Equal(DrawingReuse.NonReusable, failed.Views[0].Reuse);
        Assert.Contains(ViewNotices.For(failed.Views[0]), n => n.Level == NoticeLevel.Remark && n.Text.Contains("injected ordinary failure"));
        Assert.DoesNotContain(ViewNotices.For(failed.Views[0]), n => n.Level == NoticeLevel.Warning);
        using var hld = Solve(scene.Value, View(scene.Value, "SW", "hld")); HldFixtureComparison.Equal(hld.Views[0], failed.Views[0]);
        foreach (var source in new object[] { "SW", new Plane(new Point3d(0, 0, 5), Vector3d.ZAxis) })
        {
            var calls = NativeDrawing.HldCalls; var error = new OutOfMemoryException("injected allocation failure");
            Assert.Same(error, Assert.ThrowsAny<Exception>(() => Solve(scene.Value, View(scene.Value, source), Worker with { MeshEngineStarting = () => throw error })));
            Assert.Equal(calls, NativeDrawing.HldCalls);
        }
        using var nothing = Solve(scene.Value, View(scene.Value, new Box(Plane.WorldXY, new Interval(20, 30), new Interval(20, 30), new Interval(1, 5))));
        Assert.True(nothing.Views[0].IntervalRan); Assert.Empty(nothing.Views[0].Items); Assert.Equal(0, nothing.Views[0].NativeCalls);
    });

    /// <summary>Rhino's default limit on a facet's proportions slices this pipe into hundreds of rings.</summary>
    [RhinoFact] public void ALongThinPipeGetsFewTrianglesAllWithinTheTolerance() => host.Run(() =>
    {
        const double Radius = 10, Mesh = .1; var pipe = new Plane(new Point3d(50, -20, 30), new Vector3d(1, .3, .2));
        using var body = new Cylinder(new Circle(pipe, Radius), 10_000).ToBrep(true, true); var axis = new Line(pipe.Origin, pipe.ZAxis);
        var made = BodyMesher.Mesh([BrepReader.Read(body, Mesh, out _)!], Mesh, new()).Single(); Assert.Null(made.Failure); var count = 0; var wall = 0;
        for (var f = 0; f < made.Faces.Length; f++)
        {
            var (points, corners) = made.Faces[f]; count += corners.Length / 3; if (body.Faces[f].IsPlanar()) continue;
            Point3d At(int corner) => new(points[3 * corner], points[3 * corner + 1], points[3 * corner + 2]);
            for (var t = 0; t < corners.Length; t += 3)
            {
                wall++; Point3d a = At(corners[t]), b = At(corners[t + 1]), c = At(corners[t + 2]);
                foreach (var p in new[] { a, b, c, (a + b) / 2, (b + c) / 2, (c + a) / 2, (a + b + c) / 3 }) Assert.InRange(axis.DistanceTo(p, false), Radius - Mesh, Radius + 1e-6);
            }
        }
        Assert.InRange(count, 50, 500); Assert.True(wall > 0);
    });

    /// <summary>A curve names no face, so a little under one it still counts as drawn on it: 0.25 mm with the finest mesh.</summary>
    [RhinoTheory]
    [InlineData(.05, true)] [InlineData(.24, true)] [InlineData(.26, false)] [InlineData(.4, false)]
    public void ALooseCurveShowsUpToAQuarterMillimetreUnderAFace(double depth, bool shown) => host.Run(() =>
    {
        using var doc = Document(.1); using var slab = Cube(); using var line = new LineCurve(new Point3d(1, 5, 10 - depth), new Point3d(9, 5, 10 - depth));
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(slab, [], "slab"), new(line, [], "line")]);
        using var batch = Solve(scene.Value, View(scene.Value, "Top")); var drawing = batch.Views[0]; Assert.True(drawing.IntervalRan, drawing.Info);
        Assert.Equal(shown ? 8 : 0, Length(drawing, "line", LineClass.Visible), 3); Assert.Equal(shown ? 0 : 8, Length(drawing, "line", LineClass.Hidden), 3);
    });

    [RhinoFact] public void TooLittleMemoryFirstMakesTheMeshCoarserThenRefuses() => host.Run(() =>
    {
        using var doc = Document(.1); using var cache = new SceneCache();
        foreach (var (radius, mesh) in new[] { (2_000, "0.1"), (5_000, "0.2"), (100_000, null) })
        {
            using var ball = new Sphere(Point3d.Origin, radius).ToBrep(); using var scene = BaselineTests.Capture(doc, cache, [new(ball, [], "ball")]);
            using var drawing = IntervalDrawing.Solve(scene.Value, View(scene.Value, "Top"), Worker with { MeshEngineBudgetBytes = RasterPolicy.MinimumProjection(scene.Value.Cost) }, default, out var failure);
            if (mesh is null) { Assert.Null(drawing); Assert.True(MemoryRefusal.Is(failure!), failure!.ToString()); continue; }
            Assert.NotNull(drawing); Assert.Null(failure); Assert.Equal($"mesh tolerance={mesh} document units.", Said(drawing, "mesh tolerance=")); Assert.Equal(mesh != "0.1", drawing.Info.Contains("coarser than usual"));
            Assert.DoesNotContain(drawing.Items, p => p.Class == LineClass.Hidden); // The outline survives the coarser mesh too.
        }
    });

    /// <summary>A wall 0.6 mm out of plumb, and a curve half a metre below it: too near the wall's plane to tell from a curve drawn on it, but far below it.</summary>
    [RhinoFact] public void AWallThatHardlyLeansHidesACurveBelowIt() => host.Run(() =>
    {
        using var wall = Brep.CreateFromCornerPoints(new(0, 0, 0), new(.6, 0, 3000), new(.6, 2000, 3000), new(0, 2000, 0), .001);
        using var wire = new LineCurve(new Point3d(.12, 100, -500), new Point3d(.12, 1900, -500));
        using var drawing = Draw(.1, "Top", ("wall", wall), ("wire", wire));
        var drawn = drawing.Items.Where(p => p.SourceIdentity == "wire").ToArray(); Assert.NotEmpty(drawn); Assert.All(drawn, p => Assert.Equal(LineClass.Hidden, p.Class));
    });

    /// <summary>One face: a sheet 1 m high and 2 mm out of plumb that folds back at its foot and comes forward again below. In plan that second
    /// bend lies just inside the sheet above it.</summary>
    [RhinoTheory] [InlineData(0, 0)] [InlineData(100, 0)] [InlineData(0, 3)] [InlineData(0, 6)]
    public void ATallSheetHidesTheOutlineOfItsOwnFoldBelow(double rise, double tilt) => host.Run(() =>
    {
        double[] x = [2, 4 / 3d, 2 / 3d, 0, -.01, -5, -5, -5, .12, .12, .12, -1, -3], z = [1000, 2000 / 3d, 1000 / 3d, 0, -5, -10, -15, -20, -25, -30, -35, -40, -45];
        using var profile = new NurbsCurve(3, x.Length);
        for (var i = 0; i < x.Length; i++) profile.Points.SetPoint(i, x[i], 0, z[i]);
        for (var i = 0; i < profile.Knots.Count; i++) profile.Knots[i] = i < 3 ? 0 : 985 + 15 * (i / 3);
        Assert.True(profile.IsValid);
        using var surface = Surface.CreateExtrusion(profile, new Vector3d(0, 2000, rise)); using var sheet = surface.ToBrep(); Assert.Single(sheet.Faces); sheet.Rotate(tilt * Math.PI / 180, Vector3d.XAxis, Point3d.Origin);
        using var drawing = Draw(.1, "Top", ("sheet", sheet)); Assert.DoesNotContain("Rhino's mesher", drawing.Info);
        var below = drawing.Items.Where(p => p.Profile).Select(p => (p.Class, Box: p.DepthGeometry!.GetBoundingBox(true))).Where(p => p.Box.Min.X > .1 && p.Box.Max.X < .14).ToArray();
        double Long(LineClass c) => below.Where(p => p.Class == c).Sum(p => p.Box.Diagonal.Y);
        // Tilted, the sheet above starts 90 mm further along its slope there, and on paper its end runs almost along the line.
        var bare = Math.Sin(tilt * Math.PI / 180); Assert.InRange(Long(LineClass.Visible), 89 * bare, 200 * bare); Assert.InRange(Long(LineClass.Hidden) + Long(LineClass.Visible), 1988, 2001);
    });

    /// <summary>Seen exactly from the side, the far half of a pipe's end lies right under the near one, and the far side of the pipe under its outlines.</summary>
    [RhinoFact] public void TheFarHalfOfAPipesEndIsNotDrawnAgain() => host.Run(() =>
    {
        using var doc = Document(.1); using var pipe = new Cylinder(new Circle(Plane.WorldZX, 48), 500).ToBrep(true, true);
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(pipe, [], "pipe")]);
        using var batch = Solve(scene.Value, View(scene.Value, "Top")); var drawing = batch.Views[0]; Assert.True(drawing.IntervalRan, drawing.Info);
        Assert.All(drawing.Items, p => { Assert.Equal(LineClass.Visible, p.Class); Assert.True(p.Profile); Assert.True(p.DepthGeometry!.GetBoundingBox(true).Max.Z > -1e-3); });
        Assert.Equal(2 * 500 + 2 * 96, drawing.Items.Sum(p => { using var g = p.CopyGeometry(); using var flat = ((Curve)g).ToNurbsCurve(); return flat.GetBoundingBox(true).Diagonal.Length; }), 1);
    });

    /// <summary>A ring a little off level: its outline runs between the rows of the mesh, now just under one, now just over the next.</summary>
    [RhinoFact] public void ARoundBodyNeverHidesItsOwnOutline() => host.Run(() =>
    {
        using var ring = new Torus(Plane.WorldXY, 330, 110).ToBrep(); ring.Rotate(Math.PI / 180, new Vector3d(1, .3, 0), Point3d.Origin);
        using var drawing = Draw(.1, "Top", ("ring", ring)); Assert.NotEmpty(drawing.Items); Assert.DoesNotContain(drawing.Items, p => p.Class == LineClass.Hidden);
    });

    [RhinoFact] public void AClosedDocumentTakesAllThatIsKeptWithIt() => host.Run(() =>
    {
        var owner = new M2DPlus.Rhino.Sections.CompletedSectionVerdicts(); owner.RegisterDocument(1); owner.RegisterDocument(2);
        var kept = owner.KeptDrawings(1, owner.Epoch)!; Assert.Same(kept, owner.KeptDrawings(2, owner.Epoch));
        Assert.True(owner.ForgetDocument(2)); Assert.Null(owner.KeptDrawings(2, owner.Epoch)); var next = owner.KeptDrawings(1, owner.Epoch)!; Assert.NotSame(kept, next);
        var epoch = owner.Epoch; owner.Clear(); Assert.Null(owner.KeptDrawings(1, epoch)); Assert.NotSame(next, owner.KeptDrawings(1, owner.Epoch));
    });

    [RhinoFact] public void ADepthThatCutsKeepsWhatWasDrawnAndAnotherEngineReleasesIt() => host.Run(() =>
    {
        using var doc = Document(.1); using var box = Cube();
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(box, [], "box")]);
        var view = View(scene.Value, "Top");
        view = view with { Settings = Settings.Resolve([new("depth", view.Name, view.Kind, false, 20, .1, null)],
            [["visibility=m2d\ndepth=5\nfarclip=noline"]], DocumentUnits.Millimetres).Views[0] };
        Assert.Null(view.Cut);
        Assert.NotNull(ViewSourceCull.ResolveView(view, scene.Value.Bounds, .1).Cut);
        var kept = scene.Value.KeptDrawings!;
        using (Solve(scene.Value, view)) { Assert.Same(kept, scene.Value.KeptDrawings); Assert.True(kept.Bytes > 0); }
        using (Solve(scene.Value, View(scene.Value, "Top", "hld"))) { Assert.NotSame(kept, scene.Value.KeptDrawings); Assert.Equal(0, scene.Value.KeptDrawings!.Bytes); }
    });

    /// <summary>A mesh that did not fit is not tried again, and the shapes of the coarser one stay.</summary>
    [RhinoFact] public void EditsOfATooLargeSceneKeepTheCoarserMeshAndWhatStayed() => host.Run(() =>
    {
        using var doc = Document(.1); using var cache = new SceneCache(); using var large = new Sphere(Point3d.Origin, 3000).ToBrep(); string? first = null;
        for (var step = 0; step < 3; step++)
        {
            var balls = Enumerable.Range(0, 6).Select(i => { var ball = large.DuplicateBrep(); ball.Translate(7000 * i + (i == 0 ? 50 * step : 0), 0, 0); return ball; }).ToArray();
            using var scene = BaselineTests.Capture(doc, cache, balls.Select((b, i) => new CaptureInput(b, [i], "ball " + i))); var view = View(scene.Value, "Top");
            ViewDrawing Draw(NativeSettings settings) => IntervalDrawing.Solve(scene.Value, view, settings with { MeshEngineBudgetBytes = 192L << 20 }, default, out _)!;
            using var drawing = Draw(Worker); first ??= Said(drawing, "mesh tolerance="); Assert.Contains("coarser than usual", drawing.Info); Assert.Equal(first, Said(drawing, "mesh tolerance="));
            Assert.Equal(step == 0 ? "changed=6" : "changed=2", Said(drawing, "changed=")); // one is gone, one is new
            using var fresh = Draw(Worker with { Component = Guid.NewGuid() }); Assert.Equal(Lines(fresh), Lines(drawing)); foreach (var ball in balls) ball.Dispose();
        }
    });

    /// <summary>A view's key holds the scene's cost and so the full reservation, but not that less memory was free.</summary>
    [RhinoFact] public void ACoarserDrawingIsReusedOnlyWhenItHadTheFullReservation() => host.Run(() =>
    {
        using var doc = Document(.1); var balls = Enumerable.Range(0, 8).Select(i => new Sphere(new Point3d(25_000 * i, 0, 0), 10_000).ToBrep()).ToArray();
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, balls.Select((b, i) => new CaptureInput(b, [i], "ball " + i)));
        var view = View(scene.Value, "Top"); ViewDrawing Draw(long budget) => IntervalDrawing.Solve(scene.Value, view, Worker with { MeshEngineBudgetBytes = budget, Component = Guid.NewGuid() }, default, out _)!;
        var full = RasterPolicy.ProjectionEstimate(scene.Value.Cost); var small = RasterPolicy.MinimumProjection(scene.Value.Cost);
        using var fine = Draw(long.MaxValue); Assert.Equal(DrawingReuse.Reusable, fine.Reuse); Assert.DoesNotContain("coarser than usual", fine.Info);
        var triangles = long.Parse(Said(fine, "looked at ").Split(' ')[2]); Assert.True(2 * 200 * triangles > full, $"{triangles} triangles and as many behind them fit in {full} bytes");
        using var coarse = Draw(full); Assert.Equal(DrawingReuse.Reusable, coarse.Reuse); Assert.Contains("coarser than usual", coarse.Info);
        using var again = Draw(full); Assert.Equal(Lines(coarse), Lines(again));
        using var least = Draw(small); Assert.Equal(DrawingReuse.NonReusable, least.Reuse); Assert.Contains("coarser than usual", least.Info); foreach (var ball in balls) ball.Dispose();
    });

    [RhinoFact] public void ACurveDrawnOnAPipeShowsAndOneInsideItDoesNot() => host.Run(() =>
    {
        // Half way down the side, where the depth below the wall is 1.4 times the distance to it.
        using var doc = Document(.1); using var pipe = new Cylinder(new Circle(Plane.WorldYZ, 100), 1000).ToBrep(true, true); double Side(double depth) => (100 - depth) * Math.Sqrt(.5);
        using var on = new LineCurve(new Point3d(100, Side(.12), Side(.12)), new Point3d(900, Side(.12), Side(.12))); using var inside = new LineCurve(new Point3d(100, -Side(.5), Side(.5)), new Point3d(900, -Side(.5), Side(.5)));
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(pipe, [], "pipe"), new(on, [], "on"), new(inside, [], "inside")]);
        using var batch = Solve(scene.Value, View(scene.Value, "Top")); var drawing = batch.Views[0]; Assert.True(drawing.IntervalRan, drawing.Info);
        Assert.Equal(800, Length(drawing, "on", LineClass.Visible), 3); Assert.Equal(800, Length(drawing, "inside", LineClass.Hidden), 3);
    });

    private sealed class Immediate(Action<JobProgress> then) : IProgress<JobProgress> { public void Report(JobProgress value) => then(value); }

    /// <summary>A line of many short segments inside a box: next to nothing to mesh or to draw, much work for the engine.</summary>
    private static PolylineCurve Zigzag(int count) => new(Enumerable.Range(0, count).Select(i => new Point3d(1 + 8d * i / count, 1 + 8 * (i & 1), 5)));

    [RhinoFact] public void WhenTheEngineItselfRefusesForMemoryTheWholeViewGoesToHld() => host.Run(() =>
    {
        using var doc = Document(); using var body = Cube();
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "body")]);
        // One of the engine's threads refuses. In a drawing only very many pieces can bring that about: the mesh was allowed more before.
        IntervalLine[] lines = [.. Enumerable.Range(0, 1000).Select(i => new IntervalLine([i, 0, 0, i, 1, 0]))];
        var refusal = Assert.IsType<AggregateException>(Record.Exception(() => IntervalEngine.Solve([], lines, .001, 8, 10_000))); Assert.True(MemoryRefusal.Is(refusal));
        using var batch = Solve(scene.Value, View(scene.Value, "Top"), Worker with { MeshEngineStarting = () => throw refusal }); var output = batch.Views[0];
        Assert.Equal(1, output.NativeCalls); Assert.False(output.IntervalRan); Assert.NotEmpty(output.Items); Assert.Equal(DrawingReuse.NonReusable, output.Reuse);
        Assert.Contains(output.Diagnostics, d => d.StartsWith(IntervalPolicy.Label + " engine:") && d.Contains("hidden-line work exceeds") && d.Contains("whole view"));
    });

    [RhinoFact] public void CancellingWhileTheEngineWorksStopsItAndNeverStartsHld() => host.Run(() =>
    {
        using var doc = Document(); using var body = Cube(); using var line = Zigzag(500_000);
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "body"), new(line, [], "line")]);
        using var cancel = new CancellationTokenSource(); var calls = NativeDrawing.HldCalls; var steps = new List<string>();
        // Reading and meshing are over when the lines begin. Cancelled a moment later, they are being solved.
        var report = new Immediate(p => { if (p.Step is not { } step || steps.Contains(step)) return; steps.Add(step); if (step == ViewSteps.Lines) cancel.CancelAfter(50); });
        Assert.ThrowsAny<OperationCanceledException>(() => NativeDrawing.SolveBorrowedAsync(scene.Value, new("s", "v", "f", 1), [View(scene.Value, "Top")], Worker, cancel.Token, report).GetAwaiter().GetResult());
        Assert.Equal(ViewSteps.Lines, steps[^1]); Assert.Equal(calls, NativeDrawing.HldCalls);
    });

    [RhinoFact] public void BorrowedMeshesStayUnchangedAndCancellationNeverStartsHld() => host.Run(() =>
    {
        using var doc = Document(); using var body = Cube(); using var mesh = new Mesh();
        foreach (var part in Mesh.CreateFromBrep(body, MeshingParameters.FastRenderMesh)) using (part) mesh.Append(part);
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(mesh, [], "mesh")]);
        var leaf = scene.Value.Prepare(default).Single(); var hash = GeometryFingerprint.Compute(leaf.Geometry); var view = View(scene.Value, "SW");
        using var drawing = Solve(scene.Value, view); Assert.True(drawing.Views[0].IntervalRan, drawing.Views[0].Info);
        Assert.Equal(hash, GeometryFingerprint.Compute(leaf.Geometry));
        var calls = NativeDrawing.HldCalls; using var cancel = new CancellationTokenSource(); cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => IntervalDrawing.Solve(scene.Value, view, Worker with { MeshEngineBudgetBytes = long.MaxValue }, cancel.Token, out _)); Assert.Equal(calls, NativeDrawing.HldCalls);
    });

    [RhinoFact] public void WorkerAndMacRoutesDrawTheSameLines() => host.Run(() =>
    {
        using var doc = RhinoDoc.CreateHeadless(null); doc.ModelUnitSystem = UnitSystem.Meters; doc.ModelAbsoluteTolerance = .00001;
        using var body = Brep.CreateFromBox(new BoundingBox(Point3d.Origin, new Point3d(1, 2, 3))); using var ball = new Sphere(new Point3d(1, 1, 4), 1).ToBrep();
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "body"), new(ball, [], "ball")]);
        Assert.Equal(1000, scene.Value.MillimetresPerUnit);
        var view = View(scene.Value, "SW"); using var local = Solve(scene.Value, view); Assert.True(local.Views[0].IntervalRan, local.Views[0].Info);
        using var pool = new DrawingWorkerPool(new() { Count = 1, Directory = WorkerDirectory });
        using var worker = pool.SolveAsync(scene.Value, new(scene.Value.Revision, "interval", "interval", 1), [view], new(), default).GetAwaiter().GetResult();
        Assert.Null(worker.Views[0].Error); Assert.True(worker.Views[0].IntervalRan, worker.Views[0].Info); Assert.Equal(0, worker.Views[0].NativeCalls);
        Assert.Equal(Lines(local.Views[0]), Lines(worker.Views[0]));
        var original = HostPlatform.OverrideForTests; HostPlatform.OverrideForTests = HostOs.MacOS;
        try
        {
            using var mac = DrawingExecution.SolveBorrowedAsync(scene.Value, new("s", "v", "r", 1), [view], new() { Scheduler = new(2 * WorkerMemoryPolicy.GiB) }, default, null).GetAwaiter().GetResult();
            Assert.True(mac.Views[0].IntervalRan, mac.Views[0].Info); Assert.Equal(Lines(local.Views[0]), Lines(mac.Views[0]));
        }
        finally { HostPlatform.OverrideForTests = original; }
    });
}
