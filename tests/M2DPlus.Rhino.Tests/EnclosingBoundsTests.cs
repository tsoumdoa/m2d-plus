using M2DPlus.Core;
using M2DPlus.Rhino.Experimental.PipeVisibility;
using M2DPlus.Rhino.Sections;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Xunit;

namespace M2DPlus.Rhino.Tests;

/// <summary>Rhino's tight boxes stop short of curved surfaces, by a different amount in every frame. Each case searches for
/// a turn where the box misses the limit that the body crosses, so nothing may be decided on that box alone.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class EnclosingBoundsTests(RhinoHost host)
{
    private const double Tolerance = .001;
    private static Point3d At => new(3000, 2000, 1500);

    private static Brep Shape(string kind)
    {
        switch (kind)
        {
            case "sphere": return new Sphere(Point3d.Origin, 500).ToBrep();
            case "torus": return new Torus(Plane.WorldXY, 800, 200).ToRevSurface().ToBrep();
            case "lathe":
                using (var profile = Curve.CreateInterpolatedCurve([new(200, 0, -900), new(420, 0, -500), new(250, 0, 0), new(380, 0, 500), new(150, 0, 900)], 3))
                using (var side = RevSurface.Create(profile, new Line(0, 0, 0, 0, 0, 1)).ToBrep()) return side.CapPlanarHoles(Tolerance);
            default:
                using (var rail = Curve.CreateInterpolatedCurve([new(-1500, 0, 0), new(-500, 300, 0), new(400, 200, 300), new(1500, -300, 500)], 3))
                    return Brep.CreatePipe(rail, 100, false, PipeCapMode.Flat, true, .001, .01)[0];
        }
    }

    /// <summary>Points on the surfaces: their box can only be too small, so a body reaches at least this far.</summary>
    private static Point3d[] Samples(Brep brep) => brep.Faces.Where(f => !f.IsPlanar()).SelectMany(f => Enumerable.Range(0, 121 * 121).Select(i =>
        f.PointAt(f.Domain(0).ParameterAt(i / 121 / 120d), f.Domain(1).ParameterAt(i % 121 / 120d)))).ToArray();

    private static Transform Turn(Random random)
    {
        double N() => random.NextDouble() * 2 - 1;
        return Transform.Rotation(N() * 3, new Vector3d(N(), N(), N()), Point3d.Origin);
    }

    private static Transform Placed(string placement, Transform turn) => Transform.Translation(At - Point3d.Origin) * turn * placement switch
    {
        "mirrored" => Transform.Mirror(Plane.WorldYZ),
        "nonuniform" => Transform.Scale(Plane.WorldXY, 1.5, .7, 1.1),
        _ => Transform.Identity
    };

    /// <summary>Side 0-3: left, right, bottom, top of the crop; 4: the far plane. Positive when the box ends before the body.</summary>
    private static double Gap(BoundingBox body, BoundingBox box, int side) => side switch
    { 0 => box.Min.X - body.Min.X, 1 => body.Max.X - box.Max.X, 2 => box.Min.Y - body.Min.Y, 3 => body.Max.Y - box.Max.Y, _ => body.Max.Z - box.Max.Z };

    private static RhinoDoc Document(Brep shape, Transform place, bool direct)
    {
        var doc = RhinoDoc.CreateHeadless(null); doc.ModelUnitSystem = UnitSystem.Millimeters; doc.ModelAbsoluteTolerance = Tolerance;
        if (direct) { using var body = shape.DuplicateBrep(); body.Transform(place); doc.Objects.AddBrep(body); }
        else doc.Objects.AddInstanceObject(doc.InstanceDefinitions.Add("body", "", Point3d.Origin, [shape], [new ObjectAttributes()]), place);
        return doc;
    }

    private static ViewDrawing Solve(LeaseEntry<PreparedScene>.Lease scene, ViewRequest view, bool cull)
    {
        using var batch = NativeDrawing.SolveBorrowedAsync(scene.Value, new(scene.Value.Revision, view.Revision, "test", 1), [view],
            new() { CullSources = cull, MultipleThreads = false }, default, null).GetAwaiter().GetResult();
        return WorkerCodec.RestoreDrawing(WorkerCodec.CaptureDrawing(batch.Views[0]));
    }

    [RhinoTheory]
    [InlineData("sphere", "direct")]
    [InlineData("sphere", "rotated")]
    [InlineData("sphere", "mirrored")]
    [InlineData("sphere", "nonuniform")]
    [InlineData("torus", "direct")]
    [InlineData("torus", "rotated")]
    [InlineData("torus", "mirrored")]
    [InlineData("torus", "nonuniform")]
    [InlineData("lathe", "direct")]
    [InlineData("lathe", "rotated")]
    [InlineData("lathe", "mirrored")]
    [InlineData("lathe", "nonuniform")]
    [InlineData("pipe", "direct")]
    [InlineData("pipe", "rotated")]
    [InlineData("pipe", "mirrored")]
    [InlineData("pipe", "nonuniform")]
    public void CullingKeepsEveryCurvedBodyThatCrossesACropSideOrTheFarClip(string kind, string placement) => host.Run(() =>
    {
        using var shape = Shape(kind); var samples = Samples(shape);
        var x = new Vector3d(1, .35, .2); var y = Vector3d.CrossProduct(new Vector3d(-.3, .25, 1), x);
        foreach (var frame in new[] { new Plane(At, Vector3d.ZAxis), new Plane(At, x, y), new Plane(Point3d.Origin, new Vector3d(.4, .2, -1), new Vector3d(.55, -.8, .1)) })
        foreach (var far in new[] { false, true })
        {
            var toFrame = Transform.PlaneToPlane(frame, Plane.WorldXY); var random = new Random(5);
            (double Gap, Transform Place, int Side, BoundingBox Body) worst = default;
            for (var i = 0; i < 40; i++)
            {
                var place = Placed(placement, Turn(random)); using var body = shape.DuplicateBrep();
                if (placement == "nonuniform") Assert.True(body.MakeDeformable()); // as preparation does
                body.Transform(place);
                var real = new BoundingBox(samples, toFrame * place); var tight = body.GetBoundingBox(toFrame);
                foreach (var side in far ? new[] { 4 } : [0, 1, 2, 3])
                    if (Gap(real, tight, side) is var gap && gap > worst.Gap) worst = (gap, place, side, real);
            }
            // Half the shortfall: the body crosses the limit, its tight box does not.
            var d = worst.Gap / 2; var b = worst.Body; const double room = 200;
            Assert.True(d > .05, $"no turn with a short box (far {far}, frame {frame.Origin})");
            var width = new Interval(worst.Side == 1 ? b.Max.X - d : b.Min.X - room, worst.Side == 0 ? b.Min.X + d : b.Max.X + room);
            var height = new Interval(worst.Side == 3 ? b.Max.Y - d : b.Min.Y - room, worst.Side == 2 ? b.Min.Y + d : b.Max.Y + room);
            // The box's front face is the cut. The last frame looks at the body from world zero, so its cut plane stays there.
            var depth = new Interval(far ? b.Max.Z - d : b.Min.Z - room, frame.Origin == Point3d.Origin ? 0 : b.Max.Z + room);
            Assert.True(b.Max.Z < depth.Max);
            var view = PerViewReuseTests.Resolve(new Box(frame, width, height, depth), "hidden=on", "beyond=off", "farclip=line");
            using var doc = Document(shape, worst.Place, placement == "direct"); using var scenes = new SceneCache(); using var scene = BaselineTests.Capture(doc, scenes);
            using var off = Solve(scene, view, false); using var on = Solve(scene, view, true);
            // The pipe's far sliver is under half a millimetre, too thin to certify a trim: it is reported, not drawn.
            if (far && kind == "pipe") Assert.Contains(on.Diagnostics, note => note.Contains(SectionGeometry.Grazing, StringComparison.Ordinal) ||
                note.Contains("No trustworthy halfspace certificate", StringComparison.Ordinal));
            else Assert.True(off.Items.Count > 0, $"nothing drawn (far {far}, frame {frame.Origin}, {d} mm)");
            HldFixtureComparison.Equal(off, on);
            Assert.Contains("culled 0 sources outside the view", on.Diagnostics);
        }
    });

    /// <summary>The turn whose box, in coordinates local to a horizontal plane as sections read it, ends furthest before the body's top or bottom.</summary>
    private static (double Gap, Transform Place, double Z) ShortInPlane(Brep shape, bool top)
    {
        var samples = Samples(shape); var random = new Random(5); (double Gap, Transform Place, double Z) worst = default;
        for (var i = 0; i < 80; i++)
        {
            var place = Placed("direct", Turn(random)); var real = new BoundingBox(samples, place); var z = top ? real.Max.Z : real.Min.Z;
            using var body = shape.DuplicateBrep(); body.Transform(Transform.Translation(-At.X, -At.Y, -z) * place);
            var box = body.GetBoundingBox(Transform.Identity); var gap = top ? -box.Max.Z : box.Min.Z;
            if (gap > worst.Gap) worst = (gap, place, z);
        }
        return worst;
    }

    /// <summary>The same shortfall at the section planes used to leave the body uncut or drop it.</summary>
    [RhinoTheory]
    [InlineData("sphere")]
    [InlineData("torus")]
    [InlineData("lathe")]
    public void ShallowCutsOfCurvedBodiesKeepTheirRegion(string kind) => host.Run(() =>
    {
        using var shape = Shape(kind); var worst = ShortInPlane(shape, false);
        Assert.True(worst.Gap > 5, $"{kind}: no turn with a short box");
        var plane = new Plane(new Point3d(At.X, At.Y, worst.Z + worst.Gap / 2), Vector3d.ZAxis);
        var view = PerViewReuseTests.Resolve(new Box(plane, new Interval(-3000, 3000), new Interval(-3000, 3000), new Interval(-1000, 0)));
        using var doc = Document(shape, worst.Place, true); using var scenes = new SceneCache(); using var scene = BaselineTests.Capture(doc, scenes);
        using var drawing = Solve(scene, view, true);
        Assert.Null(drawing.Error); Assert.False(drawing.Report.Quarantined);
        Assert.True(Assert.Single(drawing.Regions).Region.Area > 1000);
        Assert.DoesNotContain(drawing.Items, p => p.Class == LineClass.Unresolved);
        // Pipes cannot trim, so it must see the crossing too and hand the view to HLD.
        Assert.Contains("front plane cuts 1 object", PipeBoxDepth.Admit(scene.Value.Prepare(default), view, Tolerance, default).Reason);
    });

    [RhinoFact] public void ACurvedSliverTooThinToCertifyDoesNotCostTheWholeBody() => host.Run(() =>
    {
        using var shape = Shape("torus"); var worst = ShortInPlane(shape, true);
        var plane = new Plane(new Point3d(At.X, At.Y, worst.Z - .1), Vector3d.ZAxis);
        var view = PerViewReuseTests.Resolve(new Box(plane, new Interval(-3000, 3000), new Interval(-3000, 3000), new Interval(-4000, 0)));
        using var doc = Document(shape, worst.Place, true); using var scenes = new SceneCache(); using var scene = BaselineTests.Capture(doc, scenes);
        using var drawing = Solve(scene, view, true);
        Assert.Contains(drawing.Diagnostics, note => note.Contains(SectionGeometry.Grazing, StringComparison.Ordinal));
        Assert.Contains(drawing.Items, p => p.Class == LineClass.Visible); Assert.DoesNotContain(drawing.Items, p => p.Class == LineClass.Unresolved);
    });

    /// <summary>An open surface has no certificate to fall back from, so a graze its tight box misses must leave it untrimmed.</summary>
    [RhinoTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOpenSurfaceGrazingAPlaneKeepsItsLines(bool far) => host.Run(() =>
    {
        using var ball = Shape("sphere"); using var bowl = Assert.Single(ball.Trim(Plane.WorldXY, Tolerance)); Assert.False(bowl.IsSolid);
        var samples = Samples(bowl); var random = new Random(5); var turns = 0; var lost = "";
        for (var i = 0; i < 20; i++)
        {
            var place = Placed("direct", Turn(random)); var real = new BoundingBox(samples, place); var z = far ? real.Min.Z : real.Max.Z;
            using var body = bowl.DuplicateBrep(); body.Transform(Transform.Translation(-At.X, -At.Y, -z) * place);
            var box = body.GetBoundingBox(Transform.Identity); if ((far ? box.Min.Z : -box.Max.Z) < 1) continue;
            turns++; using var doc = Document(bowl, place, true); using var scenes = new SceneCache(); using var scene = BaselineTests.Capture(doc, scenes);
            double Visible(double inside)
            {
                var cut = far ? real.Max.Z + 200 : z - inside; var depth = far ? cut - z - inside : 2000;
                using var drawing = Solve(scene, PerViewReuseTests.Resolve(new Box(new Plane(new Point3d(At.X, At.Y, cut), Vector3d.ZAxis),
                    new Interval(-3000, 3000), new Interval(-3000, 3000), new Interval(-depth, 0))), true);
                Assert.Null(drawing.Error); Assert.DoesNotContain(drawing.Items, p => p.Class == LineClass.Unresolved);
                return drawing.Items.Where(p => p.Class == LineClass.Visible).Sum(p => { using var g = p.CopyGeometry(); return g is Curve c ? c.GetLength() : 0; });
            }
            var clear = Visible(-5); Assert.True(clear > 1000);
            foreach (var inside in new[] { .001, .01 }) if (Math.Abs(Visible(inside) - clear) > 1) lost += $"turn {i}, {inside} mm: {Visible(inside):F0} of {clear:F0} mm; ";
        }
        Assert.True(turns > 5); Assert.True(lost == "", lost);
    });

    /// <summary>Archiving can change a non-tight box: an extrusion's Brep comes back 20% wider. Workers must cull on the captured box.</summary>
    [RhinoFact] public void WorkersCullOnTheBoxTheKeyWasBuiltFrom() => host.Run(() =>
    {
        using var doc = RhinoDoc.CreateHeadless(null); doc.ModelUnitSystem = UnitSystem.Millimeters; doc.ModelAbsoluteTolerance = Tolerance;
        using var extrusion = Extrusion.Create(new Circle(300).ToNurbsCurve(), 500, true); Assert.NotEqual(Guid.Empty, doc.Objects.AddExtrusion(extrusion));
        using var scenes = new SceneCache(); using var scene = BaselineTests.Capture(doc, scenes);
        using var restored = WorkerCodec.RestoreScene(WorkerCodec.Capture(scene.Value, default));
        var captured = Assert.Single(scene.Value.TransportLeaves).Enclosure; Assert.True(captured.IsValid);
        Assert.Equal(captured, Assert.Single(restored.TransportLeaves).Enclosure);
        // Just clear of the captured box.
        var view = PerViewReuseTests.Resolve(new Box(new Plane(new Point3d(0, 0, 2000), Vector3d.ZAxis), new Interval(captured.Max.X + 5, 900), new Interval(-900, 900), new Interval(-3000, 0)));
        Assert.Empty(ViewSourceCull.Dependencies(scene.Value, view, true)!);
        Assert.Empty(ViewSourceCull.Filter(scene.Value.Prepare(default), view, scene.Value.Bounds, Tolerance, default));
        Assert.Empty(ViewSourceCull.Filter(restored.Prepare(default), view, restored.Bounds, Tolerance, default));
    });
}
