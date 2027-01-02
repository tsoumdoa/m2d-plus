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

namespace M2DPlus.Rhino.Tests;

/// <summary>What is round in the model is one true curve in the drawing by M2D+, and not a chain of short lines.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class IntervalVisibilityCurveTests(RhinoHost host)
{
    /// <summary>How far a curve may be from the surface it is on.</summary>
    private const double Near = .01;

    private static DrawingBatch Solve(PreparedScene scene, ViewRequest view)
    {
        var batch = NativeDrawing.SolveBorrowedAsync(scene, new(scene.Revision, "m2d", "m2d", 1), [view], new() { IsWorker = true, Scheduler = new(6 * WorkerMemoryPolicy.GiB) }, default, null).GetAwaiter().GetResult();
        Assert.Null(batch.Views[0].Error); Assert.Equal(IntervalPolicy.Name, batch.Views[0].Report.Route); return batch;
    }

    private static Dictionary<string, GeometryBase> Round()
    {
        var bump = NurbsSurface.CreateFromPoints(from i in Enumerable.Range(0, 5) from j in Enumerable.Range(0, 5) select new Point3d(330 + 20 * i, 20 * j - 40, i is 0 or 4 || j is 0 or 4 ? 0 : 55 + 9 * i - 5 * j), 5, 5, 3, 3);
        return new()
        {
            ["post"] = new Cylinder(new Circle(20), 100).ToBrep(true, true), ["cone"] = new Cone(new Plane(new Point3d(80, 0, 60), -Vector3d.ZAxis), 60, 25).ToBrep(true),
            ["ball"] = new Sphere(new Point3d(160, 0, 30), 30).ToBrep(), ["ring"] = new Torus(new Plane(new Point3d(250, 0, 10), Vector3d.ZAxis), 40, 10).ToBrep(), ["bump"] = bump.ToBrep()
        };
    }

    /// <summary>All of them, also in a block that is turned and mirrored, and half behind a wall.</summary>
    private void With(Vector3d away, Action<PreparedScene, Brep[]> look) => host.Run(() =>
    {
        using var doc = Document(.1); using var cache = new SceneCache(); var things = Round(); using var wall = Brep.CreateFromBox(new BoundingBox(-50, -70, 0, 500, -60, 25));
        var turned = Transform.Translation(away + new Vector3d(60, 150, 5)) * Transform.Rotation(.3, new Vector3d(.2, .1, 1), Point3d.Origin) * Transform.Mirror(Plane.WorldYZ); var index = doc.InstanceDefinitions.Add("round", "", Point3d.Origin, things.Values, things.Select(_ => new ObjectAttributes()));
        using var block = new InstanceReferenceGeometry(doc.InstanceDefinitions[index].Id, turned);
        var copies = things.Values.Select(t => { var copy = ((Brep)t).DuplicateBrep(); copy.Transform(turned); return copy; }).ToArray(); wall.Translate(away); foreach (var thing in things.Values) thing.Translate(away);
        using var scene = BaselineTests.Capture(doc, cache, [.. things.Select((t, i) => new CaptureInput(t.Value, [i], t.Key)), new(block, [10], "block"), new(wall, [11], "wall")]);
        look(scene.Value, [.. things.Values.Cast<Brep>(), .. copies, wall]); foreach (var body in things.Values.Concat(copies)) body.Dispose();
    });

    [RhinoTheory] [InlineData("Top")] [InlineData("Front")] [InlineData("SW")] [InlineData("cropped")]
    public void RoundThingsComeOutAsTrueCurves(string name) => With(Vector3d.Zero, (scene, bodies) =>
    {
        using var batch = Solve(scene, View(scene, name == "cropped" ? new Box(Plane.WorldZX, new Interval(7, 90), new Interval(-13, 400), new Interval(-100, 300)) : name)); var drawing = batch.Views[0]; var z = drawing.Frame.Plane.ZAxis; Assert.NotEmpty(drawing.Items);
        foreach (var piece in drawing.Items)
        {
            using var drawn = (Curve)piece.CopyGeometry(); var space = (Curve)piece.DepthGeometry!; var what = $"{piece.SourceIdentity} {piece.Class} {drawn.GetType().Name} from {drawn.PointAtStart} to {drawn.PointAtEnd}";
            // Straight, a part of a circle, or smooth with few points.
            Assert.True(drawn is LineCurve or ArcCurve or NurbsCurve { Degree: > 1, Points.Count: < 70 }, what); Assert.True(drawn is LineCurve || !drawn.IsLinear(Near / 2), what + " is straight");
            Assert.True(drawn.IsValid && space.IsValid && drawn.GetLength() > 0 && drawn.NormalizedLengthParameters([.25, .5, .75], 1e-8) is { Length: 3 }, what);
            foreach (var at in Enumerable.Range(0, 21).Select(k => drawn.Domain.ParameterAt(k / 20d)))
            {
                Point3d p = space.PointAt(at), q = drawn.PointAt(at); var off = q - p; Assert.True((off - off * z * z).Length <= Near, $"{what}: at {at} it is not over its place in space");
                // The depth of a round line that is seen from its side is given in steps.
                var near = bodies.Min(b => p.DistanceTo(b.ClosestPoint(p))); Assert.True(near <= (drawn is LineCurve && space is not LineCurve ? 10 : 1.01) * Near, $"{what} is {near} off its surface at {p}");
                if (!piece.Profile) continue;
                // Away from the edges it is where the surface turns from the viewer.
                foreach (var b in bodies) if (!b.Edges.Any(e => e.ClosestPoint(p, out _, 2 * Near)) && b.ClosestPoint(p, out _, out _, out _, out _, 2 * Near, out var normal)) Assert.InRange(Math.Abs(normal * z), 0, .05);
            }
        }
        // From above all but the bump and the parts in the turned block are circles.
        if (name == "Top") foreach (var (id, count) in new[] { ("post", 1), ("cone", 1), ("ball", 1), ("ring", 2) }) Assert.Equal(count, drawing.Items.Count(p => p.SourceIdentity == id && p.Class == LineClass.Visible && p.Geometry is ArcCurve { IsCompleteCircle: true }));
        Assert.Contains(drawing.Items, p => p.Class == LineClass.Hidden || name == "Top");
    });

    /// <summary>Every border is closed, so that it takes a hatch, and encloses the area it says, so that regions can be merged.</summary>
    [RhinoTheory] [InlineData("plan")] [InlineData("far")] [InlineData("cropped")] [InlineData("section")] [InlineData("leaning")]
    public void RoundThingsAreCutInTrueCurves(string name) { var away = name == "far" ? new Vector3d(1.2e6, -3.4e6, 5e4) : Vector3d.Zero; With(away, (scene, bodies) =>
    {
        var plane = name switch { "section" => Plane.WorldZX, "leaning" => new Plane(new Point3d(160, 0, 20), new Vector3d(.06, .1, 1)), _ => new Plane(new Point3d(0, 0, 12) + away, Vector3d.ZAxis) };
        var view = View(scene, name == "cropped" ? new Box(plane, new Interval(7, 385), new Interval(-13, 160), new Interval(-500, 0)) : new Box(plane, new Interval(-700, 900), new Interval(-700, 900), new Interval(-500, 0)));
        using var batch = Solve(scene, view); var drawing = batch.Views[0]; using var presented = DrawingPresentation.Apply(batch, batch.Identity, [view], []);
        foreach (var (_, loops, hatch, sources, _, status, area, why) in presented.Views[0].Regions.Select(r => r.Region))
        {
            var what = $"{sources[0]} {area} {status} {why}: "; Assert.True(area > 0 ? status == SectionStatus.Crossing && hatch is not null : status == SectionStatus.OutlineOnly, what);
            foreach (var loop in loops)
            {
                Assert.True(loop.Curve.IsValid && (loop.Curve.IsClosed || area == 0), what + loop.Curve.PointAtStart.DistanceTo(loop.Curve.PointAtEnd)); Assert.Equal(loop.Curve.GetLength(), loop.Edges.Sum(e => e.Curve.GetLength()), 1e-6);
                foreach (var (edge, origin) in loop.Edges)
                    foreach (var part in Parts(edge))
                    {
                        Assert.True(part is ArcCurve or NurbsCurve { Degree: > 1, Points.Count: < 70 } or PolylineCurve { PointCount: < 7 }, what + part.GetType().Name); Assert.NotNull(part.NormalizedLengthParameters([.25, .5, .75], 1e-8));
                        foreach (var p in Enumerable.Range(0, 41).Select(k => part.PointAt(part.Domain.ParameterAt(k / 40d))))
                        {
                            Assert.InRange(plane.DistanceTo(p), -1e-6, 1e-6); if (origin == EdgeOrigin.Crop) continue;
                            var near = bodies.Min(b => p.DistanceTo(b.ClosestPoint(p))); Assert.True(near <= Near, $"{what}{part.GetType().Name} is {near} off its surface at {p}");
                        }
                    }
            }
            if (area == 0) continue;
            foreach (var tolerance in new[] { .1, .001 })
            {
                var face = Assert.Single(Brep.CreatePlanarBreps(loops.Select(l => l.Curve), tolerance)); Assert.Equal(loops.Count, face.Loops.Count); Assert.True(Math.Abs(SectionGeometry.Area(face) - area) <= SectionGeometry.AreaError(area, tolerance), what + SectionGeometry.Area(face)); face.Dispose();
            }
        }
        // Circles are whole, and what the crop leaves of them keeps their radius.
        (string Id, double[] Radii)[] circles = name switch { "section" => [("ball", [30]), ("ring", [10])], "leaning" => [("ball", [Math.Sqrt(900 - 100 / 1.0136)])], _ => [("post", [20]), ("cone", [20]), ("ball", [24]), ("ring", [40 - Math.Sqrt(96), 40 + Math.Sqrt(96)])] };
        foreach (var (id, radii) in circles)
        {
            var loops = drawing.Regions.Where(r => r.Region.SourceIds[0] == id).SelectMany(r => r.Region.Loops).ToArray(); var arcs = loops.SelectMany(l => Parts(l.Curve)).OfType<ArcCurve>().ToArray();
            Assert.Equal(radii.Select(r => Math.Round(r, 5)), arcs.Select(a => Math.Round(a.Radius, 5)).Distinct().Order()); if (name != "cropped") { Assert.Equal(loops.Length, arcs.Length); Assert.All(arcs, a => Assert.True(a.IsCompleteCircle)); }
        }

        static IEnumerable<Curve> Parts(Curve curve) => curve is PolyCurve whole ? Enumerable.Range(0, whole.SegmentCount).Select(whole.SegmentCurve) : [curve];
    }); }

    [RhinoFact] public void APostMergesWithTheWallItStandsIn() => host.Run(() =>
    {
        using var doc = Document(.1); using var cache = new SceneCache(); using var post = new Cylinder(new Circle(20), 100).ToBrep(true, true); using var wall = Brep.CreateFromBox(new BoundingBox(10, -50, 0, 30, 50, 100));
        using var scene = BaselineTests.Capture(doc, cache, [new(post, [0], "post"), new(wall, [1], "wall")]); var view = View(scene.Value, new Box(Plane.WorldXY, new Interval(-60, 60), new Interval(-60, 60), new Interval(-500, 30)), extra: "cuts=merge");
        using var batch = Solve(scene.Value, view); Assert.Equal(2, batch.Views[0].Regions.Count); using var presented = DrawingPresentation.Apply(batch, batch.Identity, [view], []);
        var both = Assert.Single(presented.Views[0].Regions).Region; Assert.Single(both.Loops); Assert.NotNull(both.Hatch); Assert.Equal(2000 + 400 * Math.PI - (400 * Math.Acos(.5) - 10 * Math.Sqrt(300)), both.Area, .01);
    });

    /// <summary>A circle that leans a hair is still one, and what is drawn of it lies flat.</summary>
    [RhinoTheory] [InlineData(3e-5)] [InlineData(-3e-5)]
    public void AnArcIsDrawnInThePlaneOfTheDrawing(double lean) => host.Run(() =>
    {
        using var doc = Document(.1); using var cache = new SceneCache(); using var arc = new ArcCurve(new Arc(new Plane(new Point3d(5, 0, 7), new Vector3d(lean, 0, Math.Sign(lean))), 20, 4));
        using var scene = BaselineTests.Capture(doc, cache, [new(arc, [0], "arc")]); using var batch = Solve(scene.Value, View(scene.Value, "Top")); var piece = Assert.Single(batch.Views[0].Items); Curve drawn = Assert.IsType<ArcCurve>(piece.Geometry), space = Assert.IsType<ArcCurve>(piece.DepthGeometry);
        foreach (var at in Enumerable.Range(0, 21).Select(k => drawn.Domain.ParameterAt(k / 20d)))
        {
            Point3d p = space.PointAt(at), q = drawn.PointAt(at); arc.ClosestPoint(p, out var on); Assert.InRange(p.DistanceTo(arc.PointAt(on)), 0, 1e-6);
            Assert.InRange(Math.Abs(q.Z - drawn.PointAtStart.Z), 0, 1e-9); Assert.InRange(Math.Abs(q.X - p.X) + Math.Abs(q.Y - p.Y), 0, 1e-6);
        }
    });

    /// <summary>It is a straight line there, and where it runs back each place is drawn once.</summary>
    [RhinoTheory] [InlineData(180)] [InlineData(270)] [InlineData(360)]
    public void ABentEdgeSeenFromItsSideIsAStraightLine(int degrees) => host.Run(() =>
    {
        using var doc = Document(.1); using var cache = new SceneCache(); using var arc = new ArcCurve(new Arc(new Plane(new Point3d(5, 0, 7), Vector3d.ZAxis), 20, degrees * Math.PI / 180));
        using var scene = BaselineTests.Capture(doc, cache, [new(arc, [0], "arc")]); using var batch = Solve(scene.Value, View(scene.Value, "Front"));
        var lines = batch.Views[0].Items.Select(p => { Assert.Equal(LineClass.Visible, p.Class); var c = Assert.IsType<LineCurve>(p.Geometry); Assert.NotNull(c.NormalizedLengthParameters([.25, .5, .75], 1e-8)); return (From: Math.Min(c.PointAtStart.X, c.PointAtEnd.X), To: Math.Max(c.PointAtStart.X, c.PointAtEnd.X)); }).Order().ToArray();
        Assert.Equal(-15, lines[0].From, 1e-6); Assert.Equal(25, lines[^1].To, 1e-6); for (var i = 1; i < lines.Length; i++) Assert.Equal(lines[i - 1].To, lines[i].From, 1e-3);
    });
}
