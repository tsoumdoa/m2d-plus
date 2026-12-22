using M2DPlus.Core;
using M2DPlus.Core.Sections;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Xunit;
using Point = Rhino.Geometry.Point;
using static M2DPlus.Rhino.Tests.PerViewReuseTests;

namespace M2DPlus.Rhino.Tests;

/// <summary>A view is reused across scene edits only when nothing its drawing depends on changed (cross-edit-reuse.md).</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class ViewScopeKeyTests(RhinoHost host)
{
    // Fixed ids give a fixed source order: Outside comes first, so removing it shifts every later ordinal.
    private static readonly Guid Outside = Id(2), Cut = Id(3), Below = Id(4), Front = Id(5), Deep = Id(6), Low = Id(7), High = Id(8), Line = Id(9);
    private static Guid Id(int n) => new(n, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]);
    private static void Add(RhinoDoc doc, Guid id, double x0, double y0, double z0, double x1, double y1, double z1)
    {
        using var box = Brep.CreateFromBox(new BoundingBox(x0, y0, z0, x1, y1, z1));
        Assert.Equal(id, doc.Objects.AddBrep(box, new ObjectAttributes { ObjectId = id }));
    }
    /// <summary>For the view Box(): crop +/-10 about the origin, cut at z = 0, far clip at z = -10.</summary>
    private static RhinoDoc House()
    {
        var doc = RhinoDoc.CreateHeadless(null); doc.ModelUnitSystem = UnitSystem.Millimeters; doc.ModelAbsoluteTolerance = .001;
        Add(doc, Outside, 30, 0, -5, 32, 2, 4); Add(doc, Cut, -2, -3, -4, 2, 3, 4); Add(doc, Below, 3, 3, -8, 5, 5, -6);
        Add(doc, Front, 0, 0, 5, 3, 1, 6); Add(doc, Deep, 0, 0, -20, 3, 1, -19);
        Add(doc, Low, -100, -100, -100, -99, -99, -99); Add(doc, High, 99, 99, 99, 100, 100, 100);
        Assert.Equal(Line, doc.Objects.AddLine(new Point3d(-5, 1, -1), new Point3d(6, 1, -1), new ObjectAttributes { ObjectId = Line }));
        return doc;
    }
    private static void Move(RhinoDoc doc, Guid id, double x, double y, double z) =>
        Assert.Equal(id, doc.Objects.Transform(id, Transform.Translation(x, y, z), true));
    private static void Style(RhinoDoc doc, Guid id, Action<ObjectAttributes> change)
    { var a = doc.Objects.FindId(id).Attributes.Duplicate(); change(a); Assert.True(doc.Objects.ModifyAttributes(id, a, true)); }

    private static ViewRequest Scoped() { var v = PerViewReuseTests.Box(); return v with { Cut = v.Cut! with { ScopeEnabled = true, Objects = [Cut, Below] } }; }
    private static ViewRequest Uncropped() { var v = PerViewReuseTests.Box(); return v with { Cut = v.Cut! with { Crop = null } }; }
    private static ViewRequest Tilted() => PerViewReuseTests.Resolve(new Box(new Plane(new Point3d(0, 0, 0), new Vector3d(1, .3, 0), new Vector3d(-.3, 1, .2)),
        new Interval(-9, 9), new Interval(-9, 9), new Interval(-9, 0)), "hidden=on", "beyond=off", "min visible=1.5");
    private static ViewRequest Whole() => PerViewReuseTests.Resolve("Front", "hidden=on", "beyond=off", "farclip=none");
    private static readonly string[] Names = ["box", "scoped", "uncropped", "tilted", "slice", "whole"];
    /// <summary>Box; a scope excluding all but two bodies; no crop; tilted with min visible; an elevation whose default
    /// depth ends before everything but the lowest corner box; the same elevation culling nothing.</summary>
    private static ViewRequest[] Views() => [PerViewReuseTests.Box(), Scoped(), Uncropped(), Tilted(), PerViewReuseTests.Resolve("Front"), Whole()];

    private static void Edit(RhinoDoc doc, string edit)
    {
        switch (edit)
        {
            case "outside moves": Move(doc, Outside, 1, 1, 1); break;
            case "front moves": Move(doc, Front, .5, 0, 1); break;
            case "deep moves": Move(doc, Deep, .5, 0, -1); break;
            case "outside removed": Assert.True(doc.Objects.Delete(Outside, true)); break;
            case "outside added": Add(doc, Id(1), 40, 0, -5, 42, 2, 4); break;
            case "outside extrusion added": // its conversion note joins every view's Info
                using (var e = Extrusion.Create(new Circle(new Plane(new Point3d(50, 0, -5), Vector3d.ZAxis), 1).ToNurbsCurve(), 2, true))
                    Assert.NotEqual(Guid.Empty, doc.Objects.AddExtrusion(e, new ObjectAttributes { ObjectId = Id(1) })); break;
            case "outside short edges added": // counted by the tolerance warning of views that draw them
                doc.Objects.AddLine(new Point3d(40, 0, -5), new Point3d(40.0015, 0, -5), new ObjectAttributes { ObjectId = Id(1) }); break;
            case "front short edges added":
                doc.Objects.AddLine(new Point3d(0, 0, 5), new Point3d(.0015, 0, 5), new ObjectAttributes { ObjectId = Id(1) }); break;
            case "outside restyled":
                var layer = doc.Layers.Add("other", System.Drawing.Color.Green);
                Style(doc, Outside, a =>
                {
                    a.LayerIndex = layer; a.ColorSource = ObjectColorSource.ColorFromObject; a.ObjectColor = System.Drawing.Color.Red;
                    var style = new SectionStyle { HatchIndex = doc.HatchPatterns.Add(HatchPattern.Defaults.Hatch1), HatchScale = 0, BoundaryVisible = false };
                    a.SectionAttributesSource = ObjectSectionAttributesSource.FromObject; a.SetCustomSectionStyle(style);
                }); break;
            case "outside enters": Move(doc, Outside, -25, 0, 0); break;
            case "below leaves": Move(doc, Below, 40, 0, 0); break;
            case "front reaches the cut": Move(doc, Front, 4, 0, -5.5); break;
            case "deep reaches the depth": Move(doc, Deep, 4, -5, 12); break;
            case "cut moves": Move(doc, Cut, .02, 0, 0); break;
            case "only bounds": Move(doc, High, 5, 5, 5); break;
            case "unsupported added": doc.Objects.AddTextDot("dot", new Point3d(60, 0, 0)); break;
            default: throw new ArgumentOutOfRangeException(nameof(edit));
        }
    }

    // Reused views in the order of Views(). Layer ids decide clipping scope, so a layer change stays a whole-scene edit. The scoped view draws what its scope leaves out in front of the cut and
    // beyond the depth; the uncropped one has no sides to be outside of; the whole elevation always sees everything.
    [RhinoTheory]
    [InlineData("outside moves", "box scoped tilted slice")]
    [InlineData("front moves", "box uncropped tilted slice")]
    [InlineData("deep moves", "box uncropped tilted slice")]
    [InlineData("outside removed", "box scoped tilted slice")]
    [InlineData("outside added", "box scoped tilted slice")]
    [InlineData("outside extrusion added", "box scoped tilted slice")]
    [InlineData("outside short edges added", "box scoped tilted slice")]
    [InlineData("front short edges added", "box uncropped tilted slice")]
    [InlineData("outside restyled", "box scoped tilted slice")]
    [InlineData("outside enters", "slice")]
    [InlineData("below leaves", "slice")]
    [InlineData("front reaches the cut", "slice")]
    [InlineData("deep reaches the depth", "slice")]
    [InlineData("cut moves", "slice")]
    [InlineData("only bounds", "")]
    [InlineData("unsupported added", "")]
    public void EditsReuseExactlyTheViewsTheyCannotReachAndEveryViewMatchesAFreshSolve(string edit, string reused) => host.Run(() =>
    {
        using var doc = House(); using var scenes = new SceneCache(); using var pool = Pool();
        using var cache = new DrawingCache { Workers = pool }; var views = Views();
        using var before = BaselineTests.Capture(doc, scenes); using var seed = Draw(cache, before, views);
        Assert.All(seed.Views, v => { Assert.Null(v.Error); Assert.NotEmpty(v.Items); });
        Edit(doc, edit);
        using var after = BaselineTests.Capture(doc, scenes);
        if (edit != "outside restyled") Assert.NotEqual(before.Value.VisibilityRevision, after.Value.VisibilityRevision);
        using var drawn = Draw(cache, after, views, 2);
        Assert.Equal(reused, string.Join(' ', Names.Where((_, i) => drawn.Views[i].Reused)));
        using var freshCache = new DrawingCache { Workers = pool }; using var fresh = Draw(freshCache, after, views);
        Assert.All(fresh.Views, v => Assert.False(v.Reused));
        Same(fresh, drawn);
        // Undoing the edit must return the first drawings, from whichever realization is now retained.
        using var back = Draw(cache, before, views, 3); Same(seed, back);
    });

    private static void Same(DrawingBatch fresh, DrawingBatch reused)
    {
        Equal(fresh, reused);
        for (var i = 0; i < fresh.Views.Count; i++)
        {
            var a = fresh.Views[i]; var b = reused.Views[i];
            Assert.Equal(PresentationDiagnostics(a), PresentationDiagnostics(b)); Assert.Equal(PresentationInfo(a), PresentationInfo(b));
            Assert.Equal(a.ToleranceWarning, b.ToleranceWarning); Assert.Equal(a.IgnoredSummary, b.IgnoredSummary);
            Assert.Equal(a.Items.Select(p => (p.SourceIdentity, p.SourceItem, p.SourceLayer, p.SourceColour)), b.Items.Select(p => (p.SourceIdentity, p.SourceItem, p.SourceLayer, p.SourceColour)));
            Assert.Equal(a.Regions.Select(r => (r.SourceItem, r.Source.LayerPath)), b.Regions.Select(r => (r.SourceItem, r.Source.LayerPath)));
            Assert.DoesNotContain(b.Diagnostics, d => b.Reused && d.StartsWith("culled ", StringComparison.Ordinal));
        }
    }

    [RhinoFact] public void WorkerSetsReuseViewsAnEditMissesAndRedrawTheOthersFromTheCurrentScene() => host.Run(() =>
    {
        using var doc = House(); using var scenes = new SceneCache(); using var pool = Pool(true);
        using var cache = new DrawingCache { Workers = pool }; ViewRequest[] views = [PerViewReuseTests.Box(), Whole()];
        using var before = BaselineTests.Capture(doc, scenes); using var seed = Draw(cache, before, views);
        Assert.All(seed.Views, v => Assert.Equal("isolated worker", v.Realization));
        foreach (var (edit, reused) in new[] { ("outside removed", true), ("front moves", true), ("below leaves", false) })
        {
            Edit(doc, edit); using var after = BaselineTests.Capture(doc, scenes);
            using var drawn = Draw(cache, after, views, 2);
            Assert.Equal(reused, drawn.Views[0].Reused); Assert.False(drawn.Views[1].Reused);
            using var freshCache = new DrawingCache { Workers = pool }; using var fresh = Draw(freshCache, after, views);
            Same(fresh, drawn);
        }
    });

    [RhinoFact] public void KeysKeepWholeSceneInputsOfEveryRouteAndNarrowOnlyBoundedCulledViews() => host.Run(() =>
    {
        using var doc = House(); using var scenes = new SceneCache(); using var before = BaselineTests.Capture(doc, scenes);
        Edit(doc, "outside moves"); using var moved = BaselineTests.Capture(doc, scenes);
        Edit(doc, "front moves"); using var front = BaselineTests.Capture(doc, scenes);
        Edit(doc, "outside added"); using var added = BaselineTests.Capture(doc, scenes);
        static string Key(LeaseEntry<PreparedScene>.Lease scene, string settings, bool cull = true) => ViewReuseKey.Create(scene.Value,
            PerViewReuseTests.Box(0, "hidden=on", settings), new() { CullSources = cull });
        foreach (var engine in new[] { "visibility=hld", "visibility=raster", "visibility=pipes" }) Assert.Equal(Key(before, engine), Key(moved, engine));
        // Pipe eligibility inspects bodies in front of the cut; Raster's memory budget follows the whole scene's cost.
        Assert.Equal(Key(moved, "visibility=hld"), Key(front, "visibility=hld")); Assert.Equal(Key(moved, "visibility=raster"), Key(front, "visibility=raster"));
        Assert.NotEqual(Key(moved, "visibility=pipes"), Key(front, "visibility=pipes"));
        Assert.Equal(Key(front, "visibility=hld"), Key(added, "visibility=hld")); Assert.NotEqual(Key(front, "visibility=raster"), Key(added, "visibility=raster"));
        Assert.NotEqual(Key(before, "visibility=hld", cull: false), Key(moved, "visibility=hld", cull: false));
        PreparedScene Copy(double tolerance = .001, double angle = .01, bool millimetres = true) => new("copy", before.Value.TransportLeaves
            .Select(l => l with { Geometry = l.Geometry.Share() }).ToList(), new(), tolerance, millimetres, angle);
        using var a = Copy(); using var b = Copy(tolerance: .002); using var c = Copy(angle: .02); using var d = Copy(millimetres: false);
        Assert.Equal(4, new[] { a, b, c, d }.Select(s => ViewReuseKey.Create(s, PerViewReuseTests.Box(), new())).Distinct().Count());
    });

    /// <summary>The safety rule itself: whatever the solve can use from its prepared geometry must be in the key,
    /// including instances, curved bodies and boxes a fraction of a tolerance from every limit.</summary>
    [RhinoFact] public void KeyedSourcesContainEverySourceTheSolveCanUse() => host.Run(() =>
    {
        var random = new Random(20261222); var omitted = 0; var culled = 0;
        for (var round = 0; round < 40; round++)
        {
            using var doc = RhinoDoc.CreateHeadless(null); doc.ModelUnitSystem = UnitSystem.Millimeters; doc.ModelAbsoluteTolerance = .001;
            double Next(double size) => (random.NextDouble() * 2 - 1) * size;
            var origin = new Point3d(Next((round % 3) switch { 0 => 10, 1 => 1e6, _ => 1e7 }), Next(10), Next(10));
            var plane = round % 4 == 0 ? new Plane(origin, Vector3d.ZAxis) : new Plane(origin, new Vector3d(Next(1), Next(1), Next(1)), new Vector3d(Next(1), Next(1), Next(1)));
            using var unit = Brep.CreateFromBox(new BoundingBox(-1, -1, -1, 1, 1, 1));
            using var ball = new Sphere(Point3d.Origin, 1).ToBrep(); using var mesh = Mesh.CreateFromSphere(new Sphere(Point3d.Origin, 1), 12, 8);
            using var arc = new Arc(Plane.WorldXY, 1, 2.5).ToNurbsCurve();
            GeometryBase[] shapes = [unit, ball, mesh, arc, new Point(Point3d.Origin)];
            var block = doc.InstanceDefinitions.Add("b" + round, "", Point3d.Origin, [unit, ball, arc]);
            for (var i = 0; i < 60; i++)
            {
                // Put one face of the unit shape within a few tolerances of a limit of the 10 x 10 x 10 view.
                double[] at = [Next(14), Next(14), Next(14)];
                at[random.Next(3)] = random.Next(4) switch { 0 => 11, 1 => -11, 2 => 1, _ => -11 } + .0005 * random.Next(-6, 7);
                var place = Transform.PlaneToPlane(Plane.WorldXY, new Plane(plane.PointAt(at[0], at[1], at[2]), plane.XAxis, plane.YAxis));
                if (i % 3 == 0) place *= Transform.Rotation(Next(3), new Vector3d(Next(1), Next(1), 1), Point3d.Origin);
                if (i % 4 == 0) { doc.Objects.AddInstanceObject(block, i % 8 == 0 ? place * Transform.Scale(Plane.WorldXY, 1, .5, 2) : place * Transform.Scale(Point3d.Origin, .7)); continue; }
                using var copy = shapes[i % shapes.Length].Duplicate(); Assert.True(copy.Transform(place)); doc.Objects.Add(copy);
            }
            using var scenes = new SceneCache(); using var lease = BaselineTests.Capture(doc, scenes); var scene = lease.Value;
            var view = PerViewReuseTests.Resolve(new Box(plane, new Interval(-10, 10), new Interval(-10, 10), new Interval(-10, 0)));
            if (round % 3 == 1) view = view with { Cut = view.Cut! with { Crop = null } };
            view = ViewSourceCull.ResolveView(view, scene.Bounds, .001);
            var keyed = ViewSourceCull.Dependencies(scene, view, true)!.Select(l => l.Identity).ToHashSet();
            var prepared = scene.Prepare(default); var cut = view.Cut!;
            var drawn = ViewSourceCull.Drawn(ViewSourceCull.Filter(prepared, view, scene.Bounds, .001, default), view, scene.Bounds, .001);
            Assert.All(drawn, s => Assert.Contains(s.Identity, keyed));
            foreach (var source in prepared.Where(s => !keyed.Contains(s.Identity)))
            {
                if (ViewSourceCull.Filter([source], view, scene.Bounds, .001, default).Count == 0) { culled++; continue; }
                // Not culled, so the section route must have no use for it.
                if (source.Geometry is Brep or Mesh) Assert.Equal(SectionProjectionRelation.Excluded, SectionProjectionBounds.Classify(source.Geometry, cut.Plane, null, .001));
                else if (source.Geometry is Curve curve) Assert.Empty(M2DPlus.Rhino.Sections.SectionPreparation.ClipCurve(curve, cut.Plane, null, .001));
                else Assert.True(cut.Plane.DistanceTo(Assert.IsType<Point>(source.Geometry).Location) > 0);
                omitted++;
            }
        }
        Assert.True(omitted > 100 && culled > 100, $"{omitted} in front, {culled} culled");
    });

    private static Mesh DoublePrecisionSphere()
    {
        using var single = Mesh.CreateFromSphere(new Sphere(Point3d.Origin, 1), 12, 8);
        var mesh = new Mesh(); mesh.Vertices.UseDoublePrecisionVertices = true;
        foreach (var p in single.Vertices.ToPoint3dArray()) mesh.Vertices.Add(p.X * 1.1, p.Y * 1.2, p.Z * 1.3);
        mesh.Faces.AddFaces(single.Faces); return mesh;
    }

    /// <summary>The tightest case for the same rule: each limit of the view is put half a tolerance inside the solve's
    /// own box of one source, so the solve keeps it and any box or margin that falls short in the key loses it. Rhino's
    /// boxes do fall short: single precision for meshes of either kind (0.5 mm at 1e7 mm), and percents of the size on
    /// curved surfaces.</summary>
    [RhinoTheory]
    [InlineData("placed")]
    [InlineData("instance")]
    [InlineData("nonuniform instance")]
    [InlineData("instance of a far definition")]
    public void SourcesTheSolveBarelyKeepsAreKeyed(string kind) => host.Run(() =>
    {
        var random = new Random(20261223); double Next(double size) => (random.NextDouble() * 2 - 1) * size;
        const double tolerance = .001; var barely = 0; var front = 0;
        foreach (var far in new[] { 0, 1e5, 1e7 })
        {
            using var doc = RhinoDoc.CreateHeadless(null); doc.ModelUnitSystem = UnitSystem.Millimeters; doc.ModelAbsoluteTolerance = tolerance;
            using var box = Brep.CreateFromBox(new BoundingBox(-1, -1, -1, 1, 1, 1)); using var ball = new Sphere(Point3d.Origin, 1).ToBrep();
            using var torus = new Torus(Plane.WorldXY, 2, .5).ToRevSurface().ToBrep(); using var arc = new ArcCurve(new Arc(Plane.WorldXY, 1, 2.5));
            using var mesh = DoublePrecisionSphere(); using var single = Mesh.CreateFromSphere(new Sphere(Point3d.Origin, 1.1), 12, 8);
            GeometryBase[] shapes = [box, ball, torus, arc, mesh, single];
            for (var i = 0; i < 48; i++)
            {
                using var shape = shapes[i % shapes.Length].Duplicate();
                // Without a translation Rhino's transformed boxes of curved surfaces are far too small, not just percents.
                var place = Transform.Translation(Next(far), Next(far), 0) *
                    (i < 24 ? Transform.Identity : Transform.Rotation(Next(3), new Vector3d(Next(1), Next(1), 1), Point3d.Origin)) * Transform.Scale(Point3d.Origin, 1 + i % 5);
                if (kind == "nonuniform instance") place *= Transform.Scale(Plane.WorldXY, 1, .5, 2);
                if (kind == "placed") { Assert.True(shape.Transform(place)); doc.Objects.Add(shape, new ObjectAttributes { ObjectId = Id(i + 1) }); continue; }
                if (kind == "instance of a far definition") { shape.Transform(Transform.Translation(3e6, 1e7, 0)); place *= Transform.Translation(-3e6, -1e7, 0); }
                doc.Objects.AddInstanceObject(doc.InstanceDefinitions.Add("b" + i, "", Point3d.Origin, [shape]), place, new ObjectAttributes { ObjectId = Id(i + 1) });
            }
            using var scenes = new SceneCache(); using var lease = BaselineTests.Capture(doc, scenes); var scene = lease.Value;
            var index = scene.TransportLeaves.Select((l, i) => (l.Identity, i)).ToDictionary(l => l.Identity, l => l.i);
            foreach (var source in scene.Prepare(default))
            {
                var centre = random.Next(2) == 0 ? source.Geometry.GetBoundingBox(false).Center : Point3d.Origin; var turn = random.Next(3);
                var plane = turn == 0 ? new Plane(centre, Vector3d.ZAxis) : new Plane(centre, new Vector3d(1, turn == 1 ? Next(.05) : Next(1), 0), new Vector3d(0, 1, turn == 1 ? Next(.05) : Next(1)));
                var solved = source.Geometry.GetBoundingBox(Transform.PlaneToPlane(plane, Plane.WorldXY)); const double half = tolerance / 2;
                Interval x = new(solved.Min.X - 50, solved.Max.X + 50), y = new(solved.Min.Y - 50, solved.Max.Y + 50); var basis = PerViewReuseTests.Box();
                void Check(Plane at, Interval? u, Interval? v, double depth, ref int count)
                {
                    var view = basis with { Settings = basis.Settings, Cut = basis.Cut! with { Plane = at, Crop = u is { } a && v is { } b ? new Rectangle3d(at, a, b) : null, SourceDepth = depth } };
                    var drawn = ViewSourceCull.Drawn(ViewSourceCull.Filter([source], view, scene.Bounds, tolerance, default), view, scene.Bounds, tolerance);
                    var keyed = ViewSourceCull.Dependencies(scene, view, true)!;
                    if (drawn.Count == 1) { count++; Assert.True(keyed.Any(l => l.Identity == source.Identity), $"{source.Geometry.GetType().Name} {index[source.Identity]} at {far}: drawn but not keyed"); }
                    if (u is not null) return;
                    // An uncropped cut is framed from input boxes: they must all belong to keyed sources.
                    var kept = keyed.Select(l => scene.FrameBounds[index[l.Identity]]);
                    var settings = Settings.Resolve([new("v", view.Name, view.Kind, true, 50, tolerance, depth)], [["farclip=noline"]], DocumentUnits.Millimetres).Views[0];
                    var framed = view with { Settings = settings };
                    Assert.Equal(DrawingFrames.Resolve(framed, scene.FrameBounds, scene.Bounds, tolerance), DrawingFrames.Resolve(framed, kept, scene.Bounds, tolerance));
                }
                // Depths keep every source on the near side of the far clip while a crop side is tested.
                var deep = Math.Max(0, -solved.Min.Z) + 50;
                Check(plane, new(x.Min, solved.Min.X - half), y, deep, ref barely); Check(plane, new(solved.Max.X + half, x.Max), y, deep, ref barely);
                Check(plane, x, new(y.Min, solved.Min.Y - half), deep, ref barely); Check(plane, x, new(solved.Max.Y + half, y.Max), deep, ref barely);
                // The far clip just above it, then the cut just below the loose box that section classification reads.
                var above = plane; above.Origin += plane.Normal * (solved.Max.Z + half + 5); Check(above, null, null, 5, ref barely);
                var loose = source.Geometry.GetBoundingBox(false).GetCorners().Min(plane.DistanceTo);
                var below = plane; below.Origin += plane.Normal * (loose - half); Check(below, null, null, 50, ref front);
                below.Origin -= plane.Normal * 1.5 * tolerance; Check(below, null, null, 50, ref front); // Now excluded; its frame box may still cross.
            }
        }
        Assert.True(barely > 600 && front > 120, $"{barely} at a limit, {front} at the cut");
    });
}
