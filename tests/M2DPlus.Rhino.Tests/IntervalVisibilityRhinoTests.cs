using M2DPlus.Core;
using M2DPlus.Core.Experimental;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;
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
        var retained = scene.Value.GeometryStore!;
        using var second = Solve(scene.Value, plain);
        Assert.True(retained.Retired);
        Assert.NotSame(retained, scene.Value.GeometryStore);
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
        using var buried = new LineCurve(new Point3d(1, 5, 9.7), new Point3d(9, 5, 9.7));
        using var front = new LineCurve(new Point3d(1, 5, 10.3), new Point3d(9, 5, 10.3));
        using var cross = new LineCurve(new Point3d(-1, 5, 5), new Point3d(11, 5, 5));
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
            Assert.Equal(1000 * Math.PI, Length(drawing, "ball", LineClass.Visible), 2);
        }
    });

    [RhinoFact] public void SectionsCropCutOnlyAndGlassKeepTheirOrdinaryContracts() => host.Run(() =>
    {
        using var doc = Document(); using var body = Cube();
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "body")]);
        var box = new Box(Plane.WorldXY, new Interval(-1, 11), new Interval(-1, 11), new Interval(1, 5));
        var view = View(scene.Value, box, extra: "farclip=line"); var before = NativeDrawing.HldCalls;
        using var batch = Solve(scene.Value, view); var drawing = batch.Views[0]; Assert.Null(drawing.Error); Assert.True(drawing.IntervalRan, drawing.Info);
        Assert.Equal("Route C physical section + " + IntervalPolicy.Name, drawing.Report.Route);
        Assert.Equal(before, NativeDrawing.HldCalls); Assert.Equal(100, drawing.Regions.Sum(r => r.Region.Area), 3);
        Assert.All(drawing.Items, p => { using var g = p.CopyGeometry(); Assert.All(g.GetBoundingBox(true).GetCorners(), q => Assert.True(NativeDrawing.Inside(q, drawing.Frame, .002))); });
        using var sections = Solve(scene.Value, View(scene.Value, box, extra: "farclip=line\ncutonly=on"));
        Assert.False(sections.Views[0].IntervalRan); Assert.Equal(before, NativeDrawing.HldCalls); Assert.Empty(sections.Views[0].Items);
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
        var view = View(scene.Value, "SW"); var frame = view.Resolve(scene.Value.Bounds, .001);
        var input = scene.Value.Prepare(default).Select(s => new VisibilityInput(s.Geometry, s)).ToArray();
        // No reservation: refused before any allocation.
        using var refused = new ViewDrawing { Frame = frame, Tolerance = .001, Settings = view.Settings }; var report = refused.Report;
        ProjectionRoute.Solve(input, refused, view, new() { Scheduler = new(1024 * 1024) }, scene.Value, default);
        Assert.Equal(1, refused.NativeCalls); Assert.False(refused.IntervalRan); Assert.Equal(report, refused.Report); Assert.NotEmpty(refused.Items);
        Assert.Contains(refused.Diagnostics, d => d.StartsWith(IntervalPolicy.Label + " engine:") && d.Contains("memory admission") && d.Contains("whole view"));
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
        using var empty = new ViewDrawing { Settings = view.Settings };
        ProjectionRoute.Solve([], empty, view, new(), scene.Value, default); Assert.True(empty.IntervalRan); Assert.Equal(0, empty.NativeCalls);
    });

    /// <summary>Rhino's default limit on a facet's proportions slices this pipe into hundreds of rings.</summary>
    [RhinoFact] public void ALongThinPipeGetsFewTrianglesAllWithinTheTolerance() => host.Run(() =>
    {
        const double Radius = 10, Mesh = .1; var pipe = new Plane(new Point3d(50, -20, 30), new Vector3d(1, .3, .2));
        using var body = new Cylinder(new Circle(pipe, Radius), 10_000).ToBrep(true, true);
        var view = ViewRequest.Parse("Top"); var frame = view.Resolve(body.GetBoundingBox(true), .1);
        var batch = new ProjectionBatch("test", RasterPolicy.MeshBytes, [new(body, new PreparedLeaf("pipe", [], body))], view, frame, .1, .01, 1, false, long.MaxValue, default, ownMesher: true);
        try { batch.Tessellate(Mesh); } finally { batch.DisposeMeshes(); }
        Assert.InRange(batch.Triangles.Length, 50, 500);
        Assert.True(batch.WorldToLocal.TryGetInverse(out var back)); var wall = 0;
        foreach (var t in batch.Triangles.Where(t => !body.Faces[t.Face].IsPlanar()))
        {
            wall++; Point3d At(RasterBuffer.Vertex v) { var p = new Point3d(v.X, v.Y, v.Z); p.Transform(back); return p; }
            Point3d a = At(t.A), b = At(t.B), c = At(t.C); var axis = new Line(pipe.Origin, pipe.ZAxis);
            foreach (var p in new[] { a, b, c, (a + b) / 2, (b + c) / 2, (c + a) / 2, (a + b + c) / 3 })
                Assert.InRange(axis.DistanceTo(p, false), Radius - Mesh, Radius + 1e-6);
        }
        Assert.True(wall > 0);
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
        using var ball = new Sphere(Point3d.Origin, 5_000).ToBrep(); var source = new PreparedLeaf("ball", [], ball);
        var view = ViewRequest.Parse("Top"); var frame = new Rectangle3d(Plane.WorldXY, new Interval(-5_000, 5_000), new Interval(-5_000, 5_000));
        IntervalProjection.Result Run(long budget) => IntervalProjection.Solve([new(ball, source)], view, frame, .1, .01, 1, 4, false, budget, new(), default);
        using var fine = Run(long.MaxValue); Assert.False(fine.Coarser); Assert.Equal(.1, fine.MeshTolerance);
        using var coarse = Run(RasterPolicy.MeshBytes(fine.Triangles * 7L / 10));
        Assert.True(coarse.Coarser); Assert.Equal(.2, coarse.MeshTolerance, 12); Assert.True(coarse.Triangles < fine.Triangles * 6L / 10);
        Assert.DoesNotContain(coarse.Drawing.Items, p => p.Class == LineClass.Hidden); // The outline survives the coarser mesh too.
        Assert.Throws<MemoryRefusal>(() => Run(RasterPolicy.MeshBytes(1)));
    });

    /// <summary>A wall 0.6 mm out of plumb, and a curve half a metre below it: too near the wall's plane to tell from a curve drawn on it, but far below it.</summary>
    [RhinoFact] public void AWallThatHardlyLeansHidesACurveBelowIt() => host.Run(() =>
    {
        using var wall = Brep.CreateFromCornerPoints(new(0, 0, 0), new(.6, 0, 3000), new(.6, 2000, 3000), new(0, 2000, 0), .001);
        using var wire = new LineCurve(new Point3d(.12, 100, -500), new Point3d(.12, 1900, -500));
        using var result = IntervalProjection.Solve([new(wall, new PreparedLeaf("wall", [], wall)), new(wire, new PreparedLeaf("wire", [], wire))], ViewRequest.Parse("Top"),
            new Rectangle3d(Plane.WorldXY, new Interval(-50, 50), new Interval(-50, 2050)), .1, .01, 1, 4, false, long.MaxValue, new(), default);
        var drawn = result.Drawing.Items.Where(p => p.SourceIdentity.Contains("wire", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(drawn); Assert.All(drawn, p => Assert.Equal(LineClass.Hidden, p.Class));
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
        using var result = IntervalProjection.Solve([new(sheet, new PreparedLeaf("sheet", [], sheet))], ViewRequest.Parse("Top"),
            new Rectangle3d(Plane.WorldXY, new Interval(-50, 50), new Interval(-150, 2050)), .1, .01, 1, 4, false, long.MaxValue, new(), default);
        Assert.Equal(0, result.BodiesMeshedByRhino);
        var below = result.Drawing.Items.Where(p => p.Profile).Select(p => (p.Class, Box: p.DepthGeometry!.GetBoundingBox(true))).Where(p => p.Box.Min.X > .1 && p.Box.Max.X < .14).ToArray();
        double Long(LineClass c) => below.Where(p => p.Class == c).Sum(p => p.Box.Diagonal.Y);
        // Tilted, the sheet above starts 90 mm further along its slope there, and on paper its end runs almost along the line.
        var bare = Math.Sin(tilt * Math.PI / 180); Assert.InRange(Long(LineClass.Visible), 89 * bare, 200 * bare); Assert.InRange(Long(LineClass.Hidden) + Long(LineClass.Visible), 1988, 2001);
    });

    /// <summary>Seen exactly from the side, both halves of a pipe's end are outlines: one right under the other, and its face on one side of both.</summary>
    [RhinoFact] public void TheFarHalfOfAPipesEndIsHiddenAsAnOutlineToo() => host.Run(() =>
    {
        using var doc = Document(.1); using var pipe = new Cylinder(new Circle(Plane.WorldZX, 48), 500).ToBrep(true, true);
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(pipe, [], "pipe")]);
        using var batch = Solve(scene.Value, View(scene.Value, "Top")); var drawing = batch.Views[0]; Assert.True(drawing.IntervalRan, drawing.Info);
        var lines = drawing.Items.Select(p => (p.Class, p.Profile, p.DepthGeometry!.GetBoundingBox(true).Center.Z)).ToArray();
        Assert.All(lines, p => Assert.Equal(p.Z < -5 ? LineClass.Hidden : LineClass.Visible, p.Class));
        Assert.Contains(lines, p => p.Profile && p.Z < -5); Assert.Contains(lines, p => !p.Profile && p.Z < -5);
    });

    /// <summary>A ring a little off level: its outline runs between the rows of the mesh, now just under one, now just over the next.</summary>
    [RhinoFact] public void ARoundBodyNeverHidesItsOwnOutline() => host.Run(() =>
    {
        using var ring = new Torus(Plane.WorldXY, 330, 110).ToBrep(); ring.Rotate(Math.PI / 180, new Vector3d(1, .3, 0), Point3d.Origin);
        using var result = IntervalProjection.Solve([new(ring, new PreparedLeaf("ring", [], ring))], ViewRequest.Parse("Top"),
            new Rectangle3d(Plane.WorldXY, new Interval(-450, 450), new Interval(-450, 450)), .1, .01, 1, 4, false, long.MaxValue, new(), default);
        Assert.NotEmpty(result.Drawing.Items); Assert.DoesNotContain(result.Drawing.Items, p => p.Class == LineClass.Hidden);
    });

    [RhinoFact] public void DrawingGeometryFollowsContentPlacementViewAndClear() => host.Run(() =>
    {
        using var doc = Document(.1);
        using var cache = new SceneCache();
        using var box = Cube();
        using var sphere = new Sphere(new Point3d(5, 5, 12), 3).ToBrep();
        using var first = BaselineTests.Capture(doc, cache, [new(box, [], "box"), new(sphere, [], "ball")]);
        var store = first.Value.GeometryStore!;
        string[] Draw(PreparedScene scene, string name, DrawingGeometry? geometry)
        {
            var view = View(scene, name);
            var inputs = scene.Prepare(default).Select(p => new VisibilityInput(p.Geometry, p)).ToArray();
            using var result = IntervalProjection.Solve(inputs, view, view.Resolve(scene.Bounds, .1), .1, .01,
                1, 4, true, 1L << 30, new(), default, geometry);
            return Lines(result.Drawing);
        }
        var original = Draw(first.Value, "Top", store);
        Assert.Equal(0, store.Hits);
        Assert.Equal(Draw(first.Value, "SW", null), Draw(first.Value, "SW", store));
        Assert.Equal(2, store.Hits);
        using var changed = sphere.DuplicateBrep();
        changed.Translate(3, 0, 0);
        using var second = BaselineTests.Capture(doc, cache, [new(box, [], "box"), new(changed, [], "ball")]);
        Assert.Same(store, second.Value.GeometryStore);
        var edited = Draw(second.Value, "Top", store);
        Assert.Equal(3, store.Hits);
        Assert.NotEqual(original, edited);
        Assert.Equal(Draw(second.Value, "Top", null), edited);
        var leaf = second.Value.Prepare(default)[0];
        var input = new VisibilityInput(leaf.Geometry, leaf);
        var key = DrawingGeometry.Identify(input, .1, .1)!.Value;
        Assert.Null(store.Find(key with { Placement = Transform.Translation(10, 0, 0) }));
        Assert.Null(store.Find(key with { Mesh = .2 }));
        Assert.True(store.Exceeds([input], .1, .1, RasterPolicy.MeshBytes(0)));
        Assert.False(store.Exceeds([input], .1, .1, RasterPolicy.MeshBytes(100000)));
        cache.Clear();
        Assert.Null(store.Find(key));
        Assert.Null(second.Value.GeometryStore);
        Assert.Equal(edited, Draw(second.Value, "Top", store));
        Assert.Null(store.Find(key));
    });

    [RhinoFact] public void MeshesKeepSourceOrderAndFaceIdsAcrossRetriesAndThreads() => host.Run(() =>
    {
        var frame = new Rectangle3d(Plane.WorldYZ, 20, 20);
        using var cube = Cube();
        using var ball = new Sphere(Point3d.Origin, 10).ToBrep();
        using var mesh = Mesh.CreateFromBox(cube.GetBoundingBox(true), 1, 1, 1);
        var inputs = Enumerable.Range(1, 33).Select(i =>
        {
            var g = (i == 16 ? (GeometryBase)mesh : i == 32 ? ball : cube).Duplicate();
            g.Translate(i, 0, 0);
            return new VisibilityInput(g, new PreparedLeaf("i" + i, [], g));
        }).ToArray();
        try
        {
            var first = new Dictionary<double, RasterBuffer.Triangle[]>();
            foreach (var parallel in new[] { false, true })
            {
                var batch = new ProjectionBatch(IntervalPolicy.Label, RasterPolicy.MeshBytes, inputs, ViewRequest.Parse("Front"),
                    frame, .1, .01, 4, parallel, long.MaxValue, default, ownMesher: true);
                try
                {
                    foreach (var error in new[] { .1, .4 })
                    {
                        batch.Tessellate(error);
                        var direct = batch.Triangles;
                        batch.Tessellate(error);
                        Assert.NotEmpty(direct);
                        Assert.Equal(direct, batch.Triangles);
                        if (!first.TryAdd(error, direct)) Assert.Equal(first[error], direct);
                    }
                    batch.AddEdges();
                    Assert.Contains(batch.Candidates, c => c.Input == inputs[15]);
                }
                finally { batch.DisposeCandidates(); batch.DisposeMeshes(); }
            }
        }
        finally { foreach (var input in inputs) input.Geometry.Dispose(); }
    });

    [RhinoFact] public void ClosingAnotherDocumentAllowsReacquisitionButRejectsLatePublication() => host.Run(() =>
    {
        var owner = new M2DPlus.Rhino.Sections.CompletedSectionVerdicts();
        owner.RegisterDocument(1);
        owner.RegisterDocument(2);
        var store = owner.GeometryStore(1, owner.Epoch)!;
        var cells = store.Cells;
        Assert.NotNull(cells);
        Assert.True(owner.ForgetDocument(2));
        Assert.Null(store.Cells);
        Assert.Null(owner.GeometryStore(2, owner.Epoch));
        var live = owner.GeometryStore(1, owner.Epoch)!;
        Assert.NotSame(store, live);
        Assert.NotSame(cells, live.Cells);
        Assert.False(live.Retired);
        owner.Clear();
        Assert.Null(live.Cells);
    });

    [RhinoFact] public void AutomaticDepthReleasesDrawingGeometry() => host.Run(() =>
    {
        using var doc = Document(.1);
        using var cache = new SceneCache();
        using var box = Cube();
        using var scene = BaselineTests.Capture(doc, cache, [new(box, [], "box")]);
        var view = View(scene.Value, "Top");
        view = view with { Settings = Settings.Resolve([new("depth", view.Name, view.Kind, false, 20, .1, null)],
            [["visibility=m2d\ndepth=5\nfarclip=noline"]], DocumentUnits.Millimetres).Views[0] };
        Assert.Null(view.Cut);
        Assert.NotNull(ViewSourceCull.ResolveView(view, scene.Value.Bounds, .1).Cut);
        var retained = scene.Value.GeometryStore!;
        using var drawing = Solve(scene.Value, view);
        Assert.True(retained.Retired);
    });

    [RhinoFact] public void EditsOfATooLargeSceneKeepTheCoarserMeshAndItsLines() => host.Run(() =>
    {
        using var ball = new Sphere(Point3d.Origin, 3000).ToBrep();
        using var box = Cube();
        var inputs = Enumerable.Range(1, 7).Select(i =>
        {
            var g = (i == 7 ? box : ball).DuplicateBrep();
            g.Translate(7000 * i, 0, 0);
            return new VisibilityInput(g, new PreparedLeaf("u" + i, [], g)
                { DefinitionKey = GeometryFingerprint.Compute(g), Placement = Transform.Identity });
        }).ToArray();
        try
        {
            var frame = new Rectangle3d(Plane.WorldXY, 60000, 5000);
            var cache = new DrawingGeometry();
            const long budget = 640L << 20; // Six balls take 747 MiB at 0.1 mm and five 633.
            IntervalProjection.Result Draw() => IntervalProjection.Solve(inputs, ViewRequest.Parse("Top"),
                frame, .1, .01, 1, 4, true, budget, new(), default, cache);
            using var first = Draw();
            Assert.True(first.Coarser);
            Assert.True(cache.Exceeds(inputs, .1, .1, budget));
            for (var i = 0; i < 2; i++)
            {
                var old = inputs[0];
                var moved = old.Geometry.Duplicate();
                moved.Translate(50, 0, 0);
                old.Geometry.Dispose();
                inputs[0] = new(moved, old.Source with { Geometry = moved, DefinitionKey = GeometryFingerprint.Compute(moved) });
                Assert.False(cache.Exceeds(inputs, .1, .1, budget));
                using var next = Draw();
                Assert.Equal(first.MeshTolerance, next.MeshTolerance);
                using var reference = IntervalProjection.Solve(inputs, ViewRequest.Parse("Top"),
                    frame, .1, .01, 1, 4, true, budget, new(), default);
                Assert.Equal(Lines(reference.Drawing), Lines(next.Drawing));
            }
        }
        finally { foreach (var input in inputs) input.Geometry.Dispose(); }
    });

    [RhinoFact] public void FineRefusalKeepsCoarseBodiesForTheNextSolve() => host.Run(() =>
    {
        using var ball = new Sphere(Point3d.Origin, 5000).ToBrep();
        using var box = Cube();
        var inputs = Enumerable.Range(1, 16).Select(i =>
        {
            var g = (i <= 3 ? ball : box).DuplicateBrep();
            return new VisibilityInput(g, new PreparedLeaf("s" + i, [], g)
                { DefinitionKey = GeometryFingerprint.Compute(g), Placement = Transform.Identity });
        }).ToArray();
        try
        {
            var frame = new Rectangle3d(Plane.WorldXY, new Interval(-5000, 5000), new Interval(-5000, 5000));
            var cache = new DrawingGeometry();
            const long budget = 576L << 20; // Three balls take 634 MiB at 0.1 mm, and 349 at 0.2 beside the cache.
            IntervalProjection.Result Draw() => IntervalProjection.Solve(inputs, ViewRequest.Parse("Top"),
                frame, .1, .01, 1, 4, true, budget, new(), default, cache);
            using var first = Draw();
            Assert.True(first.Coarser);
            Assert.True(cache.Exceeds(inputs, .1, .1, budget));
            using var second = Draw();
            Assert.Equal(inputs.Length, cache.Hits);
            Assert.Equal(first.MeshTolerance, second.MeshTolerance);
            Assert.Equal(Lines(first.Drawing), Lines(second.Drawing));
        }
        finally { foreach (var input in inputs) input.Geometry.Dispose(); }
    });

    /// <summary>A view's key holds the scene's cost and so the full reservation, but not that less memory was free.</summary>
    [RhinoFact] public void ACoarserDrawingIsReusedOnlyWhenItHadTheFullReservation() => host.Run(() =>
    {
        using var doc = Document(.05); using var ball = new Sphere(Point3d.Origin, 10_000).ToBrep(); // 0.05 mm takes 2.5 million triangles, more than one face reserves.
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(ball, [], "ball")]);
        var view = View(scene.Value, "Top"); var input = scene.Value.Prepare(default).Select(s => new VisibilityInput(s.Geometry, s)).ToArray();
        ViewDrawing Draw(long budget)
        {
            var output = new ViewDrawing { Frame = view.Resolve(scene.Value.Bounds, .05), Tolerance = .05, Settings = view.Settings, Reuse = DrawingReuse.Reusable };
            ProjectionRoute.Solve(input, output, view, new() { IsWorker = true, MeshEngineBudgetBytes = budget }, scene.Value, default); return output;
        }
        var full = RasterPolicy.ProjectionEstimate(scene.Value.Cost); var small = RasterPolicy.MinimumProjection(scene.Value.Cost);
        using var fine = Draw(long.MaxValue); Assert.True(fine.IntervalRan, fine.Info); Assert.Equal(DrawingReuse.Reusable, fine.Reuse); Assert.DoesNotContain("coarser than usual", fine.Info);
        using var coarse = Draw(full); Assert.True(coarse.IntervalRan, coarse.Info); Assert.Equal(DrawingReuse.Reusable, coarse.Reuse); Assert.Contains("coarser than usual", coarse.Info);
        using var again = Draw(full); Assert.Equal(Lines(coarse), Lines(again));
        using var least = Draw(small); Assert.True(least.IntervalRan, least.Info); Assert.Equal(DrawingReuse.NonReusable, least.Reuse); Assert.Contains("coarser than usual", least.Info);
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

    /// <summary>A line of many short segments inside a box: next to nothing to mesh or to draw, much work for the engine.</summary>
    private static PolylineCurve Zigzag(int count) => new(Enumerable.Range(0, count).Select(i => new Point3d(1 + 8d * i / count, 1 + 8 * (i & 1), 5)));

    [RhinoFact] public void WhenTheEngineItselfRefusesForMemoryTheWholeViewGoesToHld() => host.Run(() =>
    {
        using var doc = Document(); using var body = Cube(); using var line = Zigzag(500_000);
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "body")]);
        var view = View(scene.Value, "Top", extra: "hidden=off"); var frame = view.Resolve(scene.Value.Bounds, .001);
        VisibilityInput[] cube = [.. scene.Value.Prepare(default).Select(s => new VisibilityInput(s.Geometry, s))], input = [.. cube, new(line, new PreparedLeaf("line", [], line))];
        long Run(long budget) { using var result = IntervalProjection.Solve(input, view, frame, .001, .01, 1, 8, true, budget, new(), default); return result.EstimatedBytes; }
        // The largest budget that is still too small is the one where only the last step, the engine, does not fit.
        long low = 64 * RasterPolicy.MiB, high = Run(long.MaxValue) * 2;
        while (high - low > RasterPolicy.MiB / 2) { var middle = (low + high) / 2; try { Run(middle); high = middle; } catch (Exception e) when (MemoryRefusal.Is(e)) { low = middle; } }
        var refusal = Record.Exception(() => Run(low))!; Assert.True(MemoryRefusal.Is(refusal)); Assert.Contains("hidden-line work exceeds", refusal.ToString());
        // The same refusal inside the route. Only the cube is drawn there: HLD needs minutes for the line.
        using var output = new ViewDrawing { Frame = frame, Tolerance = .001, Settings = view.Settings, Reuse = DrawingReuse.Reusable }; var report = output.Report;
        ProjectionRoute.Solve(cube, output, view, new() { IsWorker = true, MeshEngineBudgetBytes = long.MaxValue, MeshEngineStarting = () => throw refusal }, scene.Value, default);
        Assert.Equal(1, output.NativeCalls); Assert.False(output.IntervalRan); Assert.Equal(report, output.Report); Assert.NotEmpty(output.Items); Assert.Equal(DrawingReuse.NonReusable, output.Reuse);
        Assert.Contains(output.Diagnostics, d => d.StartsWith(IntervalPolicy.Label + " engine:") && d.Contains("hidden-line work exceeds") && d.Contains("whole view"));
    });

    [RhinoFact] public void CancellingWhileTheEngineWorksStopsItAndNeverStartsHld() => host.Run(() =>
    {
        using var doc = Document(); using var body = Cube(); using var line = Zigzag(500_000);
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "body")]);
        var view = View(scene.Value, "Top"); VisibilityInput[] input = [.. scene.Value.Prepare(default).Select(s => new VisibilityInput(s.Geometry, s)), new(line, new PreparedLeaf("line", [], line))];
        using var output = new ViewDrawing { Frame = view.Resolve(scene.Value.Bounds, .001), Tolerance = .001, Settings = view.Settings, Reuse = DrawingReuse.Reusable };
        using var cancel = new CancellationTokenSource(); var calls = NativeDrawing.HldCalls; var done = false;
        // Meshing, edges and outlines are over, so the lines are being solved.
        var watch = Task.Run(() => { SpinWait.SpinUntil(() => Volatile.Read(ref done) || output.Phases.Seconds.Count >= 3); cancel.Cancel(); });
        try { Assert.ThrowsAny<OperationCanceledException>(() => ProjectionRoute.Solve(input, output, view, new() { IsWorker = true, MeshEngineBudgetBytes = long.MaxValue }, scene.Value, cancel.Token)); }
        finally { Volatile.Write(ref done, true); watch.Wait(); }
        Assert.Contains(IntervalProjection.Outlines, output.Phases.Seconds.Keys);
        Assert.Equal(calls, NativeDrawing.HldCalls); Assert.Empty(output.Items); Assert.Equal(DrawingReuse.NonReusable, output.Reuse);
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
        using var output = new ViewDrawing { Frame = view.Resolve(scene.Value.Bounds, .001), Tolerance = .001 };
        Assert.ThrowsAny<OperationCanceledException>(() => ProjectionRoute.Solve([new(leaf.Geometry, leaf)], output, view, new(), scene.Value, cancel.Token));
        Assert.Equal(calls, NativeDrawing.HldCalls); Assert.Empty(output.Items);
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
