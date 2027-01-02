using M2DPlus.Core;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Sections;
using M2DPlus.Rhino.Sections;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Xunit;
using static M2DPlus.Rhino.Tests.IntervalVisibilityRhinoTests;
using Point = Rhino.Geometry.Point;

namespace M2DPlus.Rhino.Tests;

/// <summary>Whole views drawn by M2D+: cuts, fills and lines, and what it keeps from one drawing to the next.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class IntervalDrawingTests(RhinoHost host)
{
    private static NativeSettings For(Guid component = default) => new() { IsWorker = true, Scheduler = new(6 * WorkerMemoryPolicy.GiB), Component = component };
    private static DrawingBatch Solve(PreparedScene scene, ViewRequest view, NativeSettings? settings = null) =>
        NativeDrawing.SolveBorrowedAsync(scene, new(scene.Revision, "m2d", "m2d", 1), [view], settings ?? For(), default, null).GetAwaiter().GetResult();
    private static ViewDrawing Draw(PreparedScene scene, ViewRequest view, NativeSettings? settings = null)
    {
        var drawing = Solve(scene, view, settings).Views[0]; Assert.Null(drawing.Error); Assert.Equal(IntervalPolicy.Name, drawing.Report.Route);
        foreach (var curve in drawing.Items.Select(p => p.CopyGeometry()).OfType<Curve>())
            using (curve) Assert.True(curve.IsValid && curve.GetLength() is > 0 and var length && curve.DivideByLength(length / 2, true) is { Length: > 0 }, $"{curve} from {curve.PointAtStart} to {curve.PointAtEnd} is of no use");
        return drawing;
    }
    private static Box Plan(double cut, double right = 100) => new(Plane.WorldXY, new Interval(-50, right), new Interval(-50, 50), new Interval(-500, cut));
    private static Brep Block(double x0, double y0, double z0, double x1, double y1, double z1) => Brep.CreateFromBox(new BoundingBox(new Point3d(x0, y0, z0), new Point3d(x1, y1, z1)));
    private static Brep Post(double x, double y, double radius, double from, double to) => new Cylinder(new Circle(new Plane(new Point3d(x, y, from), Vector3d.ZAxis), radius), to - from).ToBrep(true, true);
    private static double Length(ViewDrawing drawing, string identity, LineClass kind) =>
        drawing.Items.Where(p => p.SourceIdentity == identity && p.Class == kind).Sum(p => { using var g = (Curve)p.CopyGeometry(); return g.GetLength(); });
    private static string Changed(ViewDrawing drawing) => drawing.Diagnostics.SelectMany(d => d.Split("; ")).Single(d => d.StartsWith("changed=", StringComparison.Ordinal));

    /// <summary>Nearly all lines of each drawing have a line of the other at the same place. Says where not.</summary>
    /// <param name="more">The objects that we may draw more of.</param>
    private static void Alike(ViewDrawing rhinos, ViewDrawing ours, LineClass[] kinds, params string[] more)
    {
        var said = kinds.SelectMany(k => new[] { Alone(rhinos, ours, k, "only by Rhino"), Alone(ours, rhinos, k, "only by M2D+", more) }).Where(s => s.Length > 0).ToArray(); Assert.True(said.Length == 0, string.Join("\n", said));
    }
    /// <param name="but">The objects whose lines are not looked at.</param>
    private static string Alone(ViewDrawing one, ViewDrawing other, LineClass kind, string what, params string[] but)
    {
        // Along a cut that is withheld the way of Rhino also draws some of the lines of the object.
        Curve[] others = [.. other.Items.Where(p => p.Class == kind || p.Class == LineClass.Unresolved).Select(p => p.CopyGeometry()).OfType<Curve>()]; var all = 0; var alone = new List<string>();
        foreach (var piece in one.Items.Where(p => p.Class == kind && !but.Contains(p.SourceIdentity)))
        {
            using var drawn = piece.CopyGeometry(); if (drawn is not Curve line) continue; var space = piece.DepthGeometry as Curve ?? line;
            foreach (var t in line.DivideByLength(.5, false) ?? [line.Domain.Mid])
            {
                all++; if (others.Any(o => o.ClosestPoint(line.PointAt(t), out _, .02))) continue;
                var p = space.PointAt(t); alone.Add(FormattableString.Invariant($"{piece.SourceIdentity[..Math.Min(4, piece.SourceIdentity.Length)]} ({p.X:0.#} {p.Y:0.#} {p.Z:0.#})"));
            }
        }
        foreach (var o in others) o.Dispose();
        return alone.Count <= .02 * all ? "" : $"{kind} {what}: {alone.Count} of {all} places, such as {string.Join(", ", alone.Where((_, i) => i % (1 + alone.Count / 12) == 0))}";
    }

    /// <summary>The same lines within a distance, in any order. Both ends and the middle of each have to agree.</summary>
    internal static void Same(ViewDrawing expected, ViewDrawing actual, double within, bool owners = true)
    {
        (string Key, Point3d[] At)[] Lines(ViewDrawing d) => [.. d.Items.Select(p =>
        { var c = (Curve)p.DepthGeometry!; return (p.Class + (owners ? " " + p.SourceIdentity : "") + (p.Profile ? " profile" : ""), new[] { c.PointAtStart, c.PointAtEnd, c.PointAtNormalizedLength(.5) }); })];
        var left = Lines(actual).ToList(); Assert.Equal(expected.Items.Count, left.Count);
        foreach (var (key, at) in Lines(expected))
        {
            var found = left.FindIndex(l => l.Key == key && (l.At.Zip(at).All(p => p.First.DistanceTo(p.Second) <= within) || l.At[0].DistanceTo(at[1]) <= within && l.At[1].DistanceTo(at[0]) <= within && l.At[2].DistanceTo(at[2]) <= within));
            Assert.True(found >= 0, $"No {key} from {at[0]} to {at[1]}"); left.RemoveAt(found);
        }
        Assert.Equal(expected.Regions.Select(r => (r.Region.Loops.Count, Math.Round(r.Region.Area, 2))).Order(), actual.Regions.Select(r => (r.Region.Loops.Count, Math.Round(r.Region.Area, 2))).Order());
    }

    [RhinoFact] public void APlanHasFillsForSolidsLinesForSheetsAndWhatIsSeenBelow() => host.Run(() =>
    {
        using var doc = Document(.01); using var outer = Post(0, 0, 10, 0, 20); using var inner = Post(0, 0, 8, -5, 25); using var pipe = Assert.Single(Brep.CreateBooleanDifference(outer, inner, .001));
        using var sheet = Brep.CreateFromCornerPoints(new(30, 0, 0), new(30, 20, 0), new(30, 20, 20), new(30, 0, 20), .001);
        using var table = Block(40, 0, 0, 60, 20, 5); using var half = Block(90, 0, 0, 110, 20, 20); using var above = Block(65, 0, 12, 80, 20, 20);
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(pipe, [0], "pipe"), new(sheet, [1], "sheet"), new(table, [2], "table"), new(half, [3], "half"), new(above, [4], "above")]);
        var view = View(scene.Value, Plan(10)); var calls = NativeDrawing.HldCalls; using var batch = Solve(scene.Value, view); var drawing = batch.Views[0]; Assert.Equal(IntervalPolicy.Name, drawing.Report.Route);
        Assert.Equal(["pipe", "sheet", "half"], drawing.Regions.Select(r => Assert.Single(r.Region.SourceIds))); SectionRegion Of(string id) => drawing.Regions.Single(r => r.Region.SourceIds[0] == id).Region;
        var ring = Of("pipe"); Assert.Equal([false, true], ring.Loops.Select(l => l.IsHole)); Assert.InRange(ring.Area, 36 * Math.PI - 1, 36 * Math.PI + 1); Assert.All(ring.Loops, l => Assert.True(l.Curve.IsClosed));
        var line = Of("sheet"); Assert.Equal(SectionStatus.OutlineOnly, line.Status); Assert.Equal(0, line.Area); Assert.Equal(20, Assert.Single(line.Loops).Curve.GetLength(), 6);
        var cut = Of("half"); Assert.Equal(SectionStatus.Crossing, cut.Status); Assert.Equal(200, cut.Area, 6);
        Assert.Equal(20, Assert.Single(cut.Loops[0].Edges, e => e.Origin == EdgeOrigin.Crop).Curve.GetLength(), 6); Assert.Equal(40, cut.Loops[0].Edges.Where(e => e.Origin == EdgeOrigin.PhysicalCut).Sum(e => e.Curve.GetLength()), 6);
        // The feet of what is cut lie under its cut lines, and every line is drawn once.
        Assert.All(drawing.Items, p => { Assert.Equal("table", p.SourceIdentity); Assert.Equal(LineClass.Visible, p.Class); Assert.Equal(5, p.DepthGeometry!.GetBoundingBox(true).Max.Z, 9); using var g = p.CopyGeometry(); Assert.Equal(10, g.GetBoundingBox(true).Min.Z, 9); });
        Assert.Equal(80, Length(drawing, "table", LineClass.Visible), 6); Assert.Equal(calls, NativeDrawing.HldCalls); Assert.Equal(0, drawing.UncertainSectionComponents);

        using var presented = DrawingPresentation.Apply(batch, batch.Identity, [view], [Plane.WorldYZ]); var shown = presented.Views[0];
        Assert.Equal(3, shown.Regions.Count); Assert.DoesNotContain(shown.Items, p => p.Class == LineClass.Unresolved);
        foreach (var region in shown.Regions) Assert.Equal(region.Region.SourceIds[0] != "sheet", region.Region.Hatch is not null);
        Assert.All(shown.Items, p => Assert.Equal(5, p.Depths.Minimum, 9)); Assert.NotEmpty(DrawingBake.Bake(doc, Guid.NewGuid(), [new BakeDrawing(shown, "m2d")]).Added);
        using var only = Draw(scene.Value, View(scene.Value, Plan(10), extra: "cutonly=on")); Assert.Empty(only.Items); Assert.Equal(drawing.Regions.Select(r => (r.Region.Id, r.Region.Area)), only.Regions.Select(r => (r.Region.Id, r.Region.Area)));
    });

    [RhinoFact] public void ThingsThatTouchShareOneLineAndOneFillWhenMerged() => host.Run(() =>
    {
        using var doc = Document(.01); using var left = Block(0, 0, 0, 10, 10, 10); using var right = Block(10, 0, 0, 20, 10, 10);
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(left, [0], "left"), new(right, [1], "right")]);
        using var top = Draw(scene.Value, View(scene.Value, "Top")); Assert.Equal(70, Length(top, "left", LineClass.Visible) + Length(top, "right", LineClass.Visible), 6); Assert.DoesNotContain(top.Items, p => p.Class == LineClass.Hidden);
        var view = View(scene.Value, Plan(5), extra: "cuts=merge"); using var batch = Solve(scene.Value, view); Assert.Equal(2, batch.Views[0].Regions.Count); Assert.Empty(batch.Views[0].Items);
        using var presented = DrawingPresentation.Apply(batch, batch.Identity, [view], []); Assert.Equal(200, Assert.Single(presented.Views[0].Regions).Region.Area, 6);
    });

    /// <summary>Beams and slabs with two bent sides, at any place and in any direction. Rounding moves the ends of an arc whose centre is far away, or that is short
    /// and flat, and for Rhino the border of such a cut was open.</summary>
    [RhinoFact] public void ACutBetweenArcsIsFilled() => host.Run(() =>
    {
        using var doc = Document(.1); var random = new Random(3); var open = new List<string>(); double Between(double least, double most) => least * Math.Pow(most / least, random.NextDouble()); double Any(double most) => (2 * random.NextDouble() - 1) * most;
        for (var n = 0; n < 80; n++)
        {
            double length = Between(5, 5000), half = length / 2, high = Math.Min(Between(.03, 30), length / 4), wide = Between(10, 1000); using var outline = new PolyCurve();
            Curve Side(Point3d from, Point3d over, Point3d to) { var side = new ArcCurve(new Arc(from, over, to)).ToNurbsCurve(); side.SetStartPoint(from); side.SetEndPoint(to); return side; }
            Point3d a = new(-half, 0, 0), b = new(half, 0, 0), c = new(half, wide, 0), d = new(-half, wide, 0);
            foreach (var part in new[] { Side(a, new(0, high, 0), b), new LineCurve(b, c), Side(c, new(0, wide + high, 0), d), new LineCurve(d, a) }) { Assert.True(outline.Append(part)); part.Dispose(); }
            using var sides = Surface.CreateExtrusion(outline, Vector3d.ZAxis * 100); using var tube = sides.ToBrep(); using var body = tube.CapPlanarHoles(.001); Assert.True(body.IsSolid);
            var place = Transform.Translation(Any(1e5), Any(1e5), Any(1e4)) * Transform.Rotation(Any(3), new Vector3d(Any(1), Any(1), Any(1)), Point3d.Origin); body.Transform(place); var plane = new Plane(new Point3d(0, 0, 50), Vector3d.ZAxis); plane.Transform(place);
            using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [0], "body")]); var view = View(scene.Value, new Box(plane, new Interval(-6000, 6000), new Interval(-6000, 6000), new Interval(-500, 0)));
            using var batch = Solve(scene.Value, view); using var presented = DrawingPresentation.Apply(batch, batch.Identity, [view], []); var cut = presented.Views[0].Regions.SingleOrDefault()?.Region;
            if (cut is { Hatch: not null } && Math.Abs(cut.Area - length * wide) < .1 + 1e-4 * length * wide && Assert.Single(cut.Loops).Curve.IsClosed) continue;
            open.Add(FormattableString.Invariant($"{length:G4} long, {wide:G4} wide, radius {(half * half + high * high) / (2 * high):G3}: {(cut is null ? "not filled" : $"area {cut.Area:G6}")}"));
        }
        Assert.True(open.Count == 0, string.Join("\n", open));
    });

    /// <summary>Move, add, delete and back again, up to three at once.</summary>
    [RhinoTheory] [InlineData(true, true)] [InlineData(false, true)] [InlineData(false, false)]
    public void EditsEndInTheSameDrawingAsFromScratch(bool plan, bool hidden) => host.Run(() =>
    {
        using var doc = Document(.1); var random = new Random(7); var things = new Dictionary<string, Brep>(); var gone = new Dictionary<string, Brep>(); using var cache = new SceneCache(); var component = Guid.NewGuid();
        Brep Thing(int i) => (i % 3) switch { 0 => Block(0, 0, 0, 12, 7, 15), 1 => Post(0, 0, 5, 0, 18), _ => Brep.CreateFromCornerPoints(new(0, 0, 0), new(14, 3, 0), new(14, 3, 16), new(0, 0, 16), .01) };
        void Move(Brep b) => b.Translate(random.Next(-3, 4) * 6, random.Next(-3, 4) * 5, random.Next(-1, 2) * 4);
        try
        {
            for (var i = 0; i < 12; i++) { var thing = Thing(i); Move(thing); things.Add("thing " + i, thing); }
            for (var step = 0; step < 14; step++)
            {
                for (var n = step == 0 ? 0 : 1 + step % 3; n > 0; n--)
                {
                    var name = things.Keys.Order().ElementAt(random.Next(things.Count));
                    switch (random.Next(4))
                    {
                        case 0 when things.Count > 6: gone[name] = things[name]; things.Remove(name); break;
                        case 1 when gone.Count > 0: var back = gone.Keys.Order().First(); things[back] = gone[back]; gone.Remove(back); break;
                        default: var moved = things[name].DuplicateBrep(); Move(moved); things[name].Dispose(); things[name] = moved; break;
                    }
                }
                using var scene = BaselineTests.Capture(doc, cache, things.OrderBy(t => t.Key, StringComparer.Ordinal).Select((t, i) => new CaptureInput(t.Value, [i], t.Key)));
                var view = View(scene.Value, plan ? Plan(8.05) : (object)"SW", extra: "hidden=" + (hidden ? "on" : "off"));
                using var after = Draw(scene.Value, view, For(component)); using var fresh = Draw(scene.Value, view, For(Guid.NewGuid())); Same(fresh, after, 1e-6);
                if (step > 0) Assert.NotEqual(Changed(fresh), Changed(after));
            }
        }
        finally { foreach (var thing in things.Values.Concat(gone.Values)) thing.Dispose(); }
    });

    [RhinoTheory] [InlineData("SW")] [InlineData("plan")]
    public void PartsOfBlocksAreDrawnLikeLooseObjects(string name) => host.Run(() =>
    {
        using var blocks = Document(.1); using var loose = Document(.1); using var body = Block(0, 0, 0, 4, 6, 10); using var post = Post(8, 3, 2, 0, 9); using var wire = new ArcCurve(new Arc(new Point3d(0, 8, 1), new Point3d(5, 9, 2), new Point3d(9, 7, 4)));
        var index = blocks.InstanceDefinitions.Add("part", "", Point3d.Origin, new GeometryBase[] { body, post, wire }, new[] { new ObjectAttributes(), new ObjectAttributes(), new ObjectAttributes() });
        var turn = Transform.Translation(20, -4, 1) * Transform.Rotation(.4, new Vector3d(.1, .2, 1), Point3d.Origin); var uneven = Transform.Translation(-15, 12, 0) * Transform.Scale(Plane.WorldXY, 1.5, 1, .8);
        foreach (var place in new[] { Transform.Identity, turn, Transform.Translation(-20, -20, 0) * Transform.Mirror(Plane.WorldYZ), Transform.Translation(12, 14, 0) * Transform.Scale(Point3d.Origin, 2), uneven })
        {
            blocks.Objects.AddInstanceObject(index, place);
            foreach (var part in new GeometryBase[] { body, post, wire.ToNurbsCurve() }) { var copy = part.Duplicate(); if (place == uneven) copy.MakeDeformable(); Assert.True(copy.Transform(place)); loose.Objects.Add(copy); }
        }
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(blocks, cache); using var others = BaselineTests.Capture(loose, cache); Assert.Equal(15, scene.Value.SourceCount); Assert.Equal(15, others.Value.SourceCount);
        object view = name == "plan" ? Plan(3.3) : name; using var drawing = Draw(scene.Value, View(scene.Value, view)); using var reference = Draw(others.Value, View(others.Value, view));
        Same(reference, drawing, .02, owners: false);
    });

    /// <summary>Our mesher takes nothing above degree 3.</summary>
    [RhinoFact] public void WhatOurMesherRefusesIsDrawnFromRhinosMesh() => host.Run(() =>
    {
        using var doc = Document(.01); var points = Enumerable.Range(0, 9).Select(i => new Point3d((i % 2 == 0 ? 20 : 14) * Math.Cos(i * Math.PI * 2 / 9), 20 * Math.Sin(i * Math.PI * 2 / 9), 0));
        using var profile = NurbsCurve.Create(true, 5, points); Assert.Equal(5, profile.Degree); using var wall = Surface.CreateExtrusion(profile, new Vector3d(0, 0, 20)); using var open = wall.ToBrep(); using var body = open.CapPlanarHoles(.001);
        using var table = Block(40, 0, 0, 60, 20, 5); using var curve = NurbsCurve.Create(false, 5, points.Select(p => p + new Vector3d(70, 0, 7)));
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [0], "body"), new(table, [1], "table"), new(curve, [2], "curve")]);
        using var plan = Draw(scene.Value, View(scene.Value, Plan(10))); Assert.Contains(plan.Diagnostics, d => d.Contains("Rhino's mesher did 1 of 2", StringComparison.Ordinal));
        using var area = AreaMassProperties.Compute(profile); Assert.InRange(Assert.Single(plan.Regions).Region.Area, area.Area * .995, area.Area * 1.005); Assert.Equal(80, Length(plan, "table", LineClass.Visible), 6);
        Assert.Equal(curve.GetLength(), Length(plan, "curve", LineClass.Visible), 2); Assert.DoesNotContain(plan.Items, p => p.SourceIdentity == "body" && p.Class == LineClass.Visible);
        using var seen = Draw(scene.Value, View(scene.Value, "SW")); Assert.Equal(profile.GetLength(), seen.Items.Where(p => p.SourceIdentity == "body" && p.Class == LineClass.Visible && p.DepthGeometry!.GetBoundingBox(true) is { Min.Z: > 19.9 }).Sum(p => ((Curve)p.DepthGeometry!).GetLength()), 2);
    });

    [RhinoFact] public void EachComponentKeepsItsOwnDrawingAndAFailureLeavesIt() => host.Run(() =>
    {
        using var doc = Document(.1); using var box = Cube(); using var ball = new Sphere(new Point3d(5, 5, 12), 3).ToBrep(); using var moved = ball.DuplicateBrep(); moved.Translate(3, 0, 0);
        using var cache = new SceneCache(); using var first = BaselineTests.Capture(doc, cache, [new(box, [0], "box"), new(ball, [1], "ball")]); using var second = BaselineTests.Capture(doc, cache, [new(box, [0], "box"), new(moved, [1], "ball")]);
        var view = View(first.Value, "Front"); NativeSettings here = For(Guid.NewGuid()), there = For(Guid.NewGuid());
        using var start = Draw(first.Value, view, here); Assert.Equal("changed=2", Changed(start)); using var other = Draw(second.Value, view, there); Assert.Equal("changed=2", Changed(other));
        using var again = Draw(first.Value, view, here); Assert.Equal("changed=0", Changed(again)); Assert.Equal(Lines(start), Lines(again));
        using var cancel = new CancellationTokenSource(); Assert.ThrowsAny<OperationCanceledException>(() => NativeDrawing.SolveBorrowedAsync(second.Value, new("s", "v", "f", 1), [view], here with { MeshEngineStarting = cancel.Cancel }, cancel.Token, null).GetAwaiter().GetResult());
        using var edit = Draw(second.Value, view, here); Assert.Equal("changed=2", Changed(edit)); Same(other, edit, 1e-9); // one is gone, one is new
        // A view of nothing takes no place, or a plane on its way through the model would leave thousands. Each component takes its own with it.
        var kept = first.Value.KeptDrawings!; Assert.Equal(2, kept.Views); using var nothing = Draw(first.Value, View(first.Value, Plan(-20)), here); Assert.Empty(nothing.Items); Assert.Equal(2, kept.Views);
        cache.CompletedVerdicts.ForgetDrawings(here.Component); Assert.Equal(1, kept.Views); using var still = Draw(second.Value, view, there); Assert.Equal("changed=0", Changed(still));
        Assert.True(kept.Bytes > 0); cache.Clear(); Assert.Null(first.Value.KeptDrawings);
    });

    /// <summary>Rhino's own box of a turned ball ends well before the ball does. A far end that somebody chose counts all the same, and an automatic one ends behind the ball.</summary>
    [RhinoFact] public void AChosenFarEndCountsWhereRhinosBoxFallsShort() => host.Run(() =>
    {
        using var doc = Document(.01); using var ball = new Sphere(Point3d.Origin, 500).ToBrep(); ball.Transform(Transform.Rotation(new Vector3d(.367, -.848, .383), Vector3d.ZAxis, Point3d.Origin));
        var glass = doc.Materials[doc.Materials.Add()]; glass.Transparency = .8; doc.Materials.Modify(glass, glass.Index, true); doc.Objects.AddBrep(ball, new() { MaterialSource = ObjectMaterialSource.MaterialFromObject, MaterialIndex = glass.Index });
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache); Assert.True(scene.Value.Bounds.Min.Z > -485, $"The box reaches down to {scene.Value.Bounds.Min.Z}");
        (double Length, double Front) Far(object source, string extra = "")
        {
            using var drawing = Draw(scene.Value, View(scene.Value, source, extra: "farclip=line\nglass=clear\n" + extra));
            return (Length(drawing, drawing.Items[0].SourceIdentity, LineClass.FarClip), drawing.Frame.Plane.OriginZ);
        }
        static double Ring(double z) => 2 * Math.PI * Math.Sqrt(500 * 500 - z * z);
        var wide = new Interval(-600, 600); Assert.Equal(Ring(-485), Far(new Box(Plane.WorldXY, wide, wide, new Interval(-485, 100))).Length, 1d);
        Assert.Equal(0, Far(new Rectangle3d(new Plane(new Point3d(0, 0, 100), Vector3d.ZAxis), wide, wide)).Length);
        var top = Far("Top", "depth=970"); Assert.InRange(top.Front - 970, -499, scene.Value.Bounds.Min.Z - 1); Assert.Equal(Ring(top.Front - 970), top.Length, 1d);
        Assert.Equal(0, Far("Top").Length);
    });

    /// <summary>An edge is where neighbours do not share their vertices. Everywhere else a mesh shows only its outline.</summary>
    [RhinoTheory] [InlineData("ball")] [InlineData("ball of loose faces")] [InlineData("box")] [InlineData("welded box")] [InlineData("roof")] [InlineData("hills")] [InlineData("torn hills")]
    public void AMeshIsDrawnAsByRhino(string what) => host.Run(() =>
    {
        using var doc = Document(.01); var extent = new BoundingBox(Point3d.Origin, new Point3d(10, 20, 30)); const int n = 12; var mesh = new Mesh();
        switch (what)
        {
            case "ball" or "ball of loose faces": mesh = Mesh.CreateFromSphere(new Sphere(Point3d.Origin, 10), 24, 12); if (what != "ball") mesh.Unweld(0, true); break;
            case "box" or "welded box": mesh = Mesh.CreateFromBox(extent, 2, 2, 2); if (what != "box") mesh.Weld(Math.PI); break;
            case "roof": foreach (var p in new Point3d[] { new(0, 0, 0), new(10, 0, 0), new(10, 10, .5), new(0, 10, .5), new(10, 20, 0), new(0, 20, 0) }) mesh.Vertices.Add(p); mesh.Faces.AddFace(0, 1, 2, 3); mesh.Faces.AddFace(3, 2, 4, 5); break;
            default:
                for (var i = 0; i <= n; i++) for (var j = 0; j <= n; j++) mesh.Vertices.Add(i * 5, j * 5, 6 * Math.Sin(i * .9) * Math.Cos(j * .7));
                for (var i = 0; i < n; i++) for (var j = 0; j < n; j++) mesh.Faces.AddFace(i * (n + 1) + j, (i + 1) * (n + 1) + j, (i + 1) * (n + 1) + j + 1, i * (n + 1) + j + 1);
                if (what == "torn hills") Assert.True(mesh.UnweldEdge(Enumerable.Range(0, mesh.TopologyEdges.Count).Where(e => mesh.TopologyEdges.EdgeLine(e) is var l && l.FromY == 25 && l.ToY == 25), true));
                break;
        }
        using (mesh)
        {
            using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(mesh, [0], "mesh")]);
            using var ours = Draw(scene.Value, View(scene.Value, "SW")); using var rhinos = Solve(scene.Value, View(scene.Value, "SW", "hld")).Views[0]; Assert.Null(rhinos.Error);
            if (what != "ball of loose faces") Alike(rhinos, ours, [LineClass.Visible, LineClass.Hidden]);
            else { Alike(rhinos, ours, [LineClass.Visible]); Assert.Empty(Alone(rhinos, ours, LineClass.Hidden, "only by Rhino")); } // of the hidden ones Rhino leaves some out
            if (!what.EndsWith("box", StringComparison.Ordinal)) return;
            using var plan = Draw(scene.Value, View(scene.Value, Plan(10))); var region = Assert.Single(plan.Regions).Region; Assert.Equal(200, region.Area, 6); Assert.Equal(SectionStatus.Crossing, region.Status); Assert.Equal(60, Assert.Single(region.Loops).Curve.GetLength(), 6);
        }
    });

    /// <summary>It comes as a polysurface whose faces run into each other smoothly, and meet at an angle along a crease.</summary>
    [RhinoFact] public void ASubDIsDrawnAsByRhino() => host.Run(() =>
    {
        using var doc = Document(.01); using var box = Mesh.CreateFromBox(new BoundingBox(Point3d.Origin, new Point3d(10, 20, 30)), 1, 1, 1);
        foreach (var creases in new[] { SubDCreationOptions.Smooth, SubDCreationOptions.InteriorCreases })
        {
            using var body = SubD.CreateFromMesh(box, creases); using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [0], "body")]);
            using var ours = Draw(scene.Value, View(scene.Value, "SW")); using var rhinos = Solve(scene.Value, View(scene.Value, "SW", "hld")).Views[0]; Assert.Null(rhinos.Error);
            Alike(rhinos, ours, [LineClass.Visible, LineClass.Hidden]); Assert.Contains(ours.Items, p => p.Class == LineClass.Visible);
            using var cut = Draw(scene.Value, View(scene.Value, Plan(10))); using var rhinosCut = Solve(scene.Value, View(scene.Value, Plan(10), "hld")).Views[0];
            Assert.Equal(Assert.Single(rhinosCut.Regions).Region.Area, Assert.Single(cut.Regions).Region.Area, .5);
        }
    });

    /// <summary>A circle seen from the side is a straight line there and back. Nothing can be done with a bent curve that lies on it.</summary>
    [RhinoTheory] [InlineData("Front")] [InlineData("Right")] [InlineData("Top")]
    public void WhatIsRoundGivesCurvesOfUseFromEverySide(string side) => host.Run(() =>
    {
        using var doc = Document(.01); Circle Around(double x, double y, Vector3d axis, double radius) => new(new Plane(new Point3d(x, y, 5), axis), radius);
        GeometryBase[] things =
        [
            Post(0, 0, 4, 0, 20), new Cone(new Plane(new Point3d(15, 20, 12), -Vector3d.ZAxis), 12, 5).ToBrep(true), new Torus(new Plane(new Point3d(30, 40, 5), Vector3d.ZAxis), 6, 2).ToBrep(),
            new Cylinder(Around(45, 60, Vector3d.YAxis, 4), 9).ToBrep(true, true), new Sphere(new Point3d(60, 80, 5), 5).ToBrep(), new ArcCurve(Around(75, 100, Vector3d.ZAxis, 5)), new ArcCurve(new Arc(Around(90, 120, Vector3d.XAxis, 5), Math.PI)),
        ];
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, things.Select((t, i) => new CaptureInput(t, [i], "thing" + i)));
        using var drawing = Draw(scene.Value, View(scene.Value, side)); Assert.Equal(things.Length, drawing.Items.Where(p => p.Class == LineClass.Visible).Select(p => p.SourceIdentity).Distinct().Count());
        foreach (var thing in things) thing.Dispose();
    });

    [RhinoFact] public void PointsAreSeenOrCounted() => host.Run(() =>
    {
        using var doc = Document(.01); using var box = Cube(); using var cache = new SceneCache();
        using var scene = BaselineTests.Capture(doc, cache, [new(box, [0], "box"), new(new Point3d(5, 5, 20), [1], "above"), new(new Point3d(5, 5, 5), [2], "inside"), new(new Point3d(15, 5, 5), [3], "beside")]);
        using var ours = Draw(scene.Value, View(scene.Value, "Top")); using var rhinos = Solve(scene.Value, View(scene.Value, "Top", "hld")).Views[0];
        foreach (var drawing in new[] { ours, rhinos })
        {
            var points = drawing.Items.Where(p => p.DepthGeometry is Point).ToArray(); Assert.Equal(["above", "beside"], points.Select(p => p.SourceIdentity).Order()); Assert.All(points, p => Assert.Equal(LineClass.Visible, p.Class));
            Assert.Equal([5d, 20], points.Select(p => ((Point)p.DepthGeometry!).Location.Z).Order()); Assert.Equal(1, drawing.HiddenPoints);
        }
    });

    /// <summary>Glass, lines where the view ends, and what the clipping plane leaves alone.</summary>
    [RhinoTheory] [InlineData("glass")] [InlineData("cut glass")] [InlineData("far end")] [InlineData("left alone")] [InlineData("glass left alone")]
    public void WhatIsAskedOfAViewIsDrawnAsByRhino(string what) => host.Run(() =>
    {
        using var doc = Document(.01); var material = doc.Materials[doc.Materials.Add()]; material.Transparency = .8; doc.Materials.Modify(material, material.Index, true);
        Guid Add(Brep body, bool glass = false)
        { using (body) return doc.Objects.AddBrep(body, glass ? new() { MaterialSource = ObjectMaterialSource.MaterialFromObject, MaterialIndex = material.Index } : new()); }
        Add(Block(0, 0, 0, 10, 10, 10)); Add(Post(25, 5, 4, 0, 6.5)); Add(Block(56, -8, 3, 66, 18, 4)); Add(Block(-30, 0, -9, 80, 20, -7));
        var cone = Add(new Cone(new Plane(new Point3d(45, 5, 14), -Vector3d.ZAxis), 14, 9).ToBrep(true)); var pane = Add(Block(-5, -6, 0, 35, -5, 11), true); var ball = Add(new Sphere(new Point3d(5, -14, 5), 4).ToBrep(), true); var roof = Add(Block(20, -2, 7, 27, 8, 9));
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache); var extra = "tolerance=0.01" + (what.Contains("glass", StringComparison.Ordinal) ? "\nglass=clear" : what == "far end" ? "\nfarclip=line" : "");
        ViewRequest Of(string engine)
        {
            if (what == "glass") return View(scene.Value, "SW", engine, extra);
            var view = View(scene.Value, what == "far end" ? new Box(Plane.WorldXY, new Interval(-50, 100), new Interval(-50, 50), new Interval(2, 6)) : Plan(6), engine, extra);
            return what.Contains("alone", StringComparison.Ordinal) ? view with { Cut = view.Cut! with { ScopeEnabled = true, Exclusion = true, Objects = [cone, pane, roof] } } : view;
        }
        using var ours = Draw(scene.Value, Of(IntervalPolicy.Key)); using var rhinos = Solve(scene.Value, Of("hld")).Views[0]; Assert.Null(rhinos.Error);
        // The way of Rhino leaves out the edges of clear glass whose two sides both face the viewer.
        Alike(rhinos, ours, [LineClass.Visible, LineClass.Hidden, LineClass.FarClip, LineClass.Unresolved], pane.ToString(), ball.ToString());
        (string, double)[] Fills(IEnumerable<DrawingRegion> regions) => [.. regions.Select(r => (r.Region.SourceIds[0], Math.Round(r.Region.Area))).Order()];
        Assert.Equal(Fills(rhinos.Regions), Fills(ours.Regions)); Assert.Equal(Fills(rhinos.OverlapOnlyRegions), Fills(ours.OverlapOnlyRegions));
        var alone = what.Contains("alone", StringComparison.Ordinal); Assert.Equal(what == "glass" ? 0 : alone ? 2 : 5, ours.Regions.Count); Assert.Equal(alone ? 1 : 0, ours.OverlapOnlyRegions.Count); // the roof is in front of the cut post
        Assert.Equal(alone, ours.Items.Any(p => p.Class == LineClass.Unresolved)); Assert.Equal(what == "far end", ours.Items.Any(p => p.Class == LineClass.FarClip));
    });
}
