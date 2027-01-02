using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.SurfaceMeshing;
using M2DPlus.Core.Placement;
using Xunit;
using Shapes = M2DPlus.Core.Tests.SurfaceMeshingTests;

namespace M2DPlus.Core.Tests;

/// <summary>Drawings of small scenes by M2D+. Lengths are in millimetres.</summary>
public sealed partial class KeptDrawingTests
{
    private const double Infinite = double.PositiveInfinity;
    /// <summary>Coarse, so that round things have few triangles.</summary>
    private const double Mesh = 1;
    private static readonly DrawnView Top = new(Affine.Identity, Infinite, -Infinite, -Infinite, -Infinite, Infinite, Infinite, .1, Mesh, 2.5, Hidden: true);
    private static readonly DrawnView Plan = Top with { Cut = 1000, Far = -50 };
    /// <summary>From the right, the front and above.</summary>
    private static readonly DrawnView Corner = Top with { Turn = Towards(new(1, -2, 1.3)) };
    private static readonly DrawnView Front = Top with { Turn = Towards(new(0, -1, 0)) };
    /// <summary>In the last one things stand on the plane and end in it, and at the far end too.</summary>
    private static readonly DrawnView[] Views = [Top, Plan, Plan with { X0 = -900, Y0 = -700, X1 = 1100, Y1 = 800, Hidden = false }, Corner, Front, Corner with { Cut = 400, Far = -1500, Tangents = true, Seams = true }, Plan with { Cut = 600, Far = -300 }];

    private static Affine Towards(Vector3 back)
    {
        var z = back.Unit(); var x = (Math.Abs(z.Z) > .999 ? Vector3.UnitY : Vector3.UnitZ).Cross(z).Unit(); var y = z.Cross(x);
        return new(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0);
    }
    private static Affine At(double x, double y, double z, double turn = 0, bool mirror = false)
    { double c = Math.Cos(turn), s = Math.Sin(turn), m = mirror ? -1 : 1; return new(c * m, -s, 0, x, s * m, c, 0, y, 0, 0, 1, z); }

    private static ObjectShape Shape(BodyData body, double mesh = Mesh)
    { var made = BodyMesher.Mesh([body], mesh, new())[0]; Assert.Null(made.Failure); return ObjectShape.Of(body, made, .0175); }

    /// <summary>A solid block from the origin.</summary>
    private static BodyData Block(double x, double y, double z) => Prism([new(0, 0, 0), new(x, 0, 0), new(x, y, 0), new(0, y, 0)], z);

    private static BodyData Prism(Vector3[] foot, double high)
    {
        var n = foot.Length; var up = new Vector3(0, 0, high); var edges = new List<EdgeData>(); var faces = new List<FaceData>(); var size = 2 * foot.Max(p => p.Length) + 1;
        for (var i = 0; i < n; i++) edges.AddRange([Shapes.Edge(Shapes.Line(foot[i], foot[(i + 1) % n])), Shapes.Edge(Shapes.Line(foot[i] + up, foot[(i + 1) % n] + up)), Shapes.Edge(Shapes.Line(foot[i], foot[i] + up))]);
        for (var i = 0; i < n; i++)
            faces.Add(new(Shapes.Flat(foot[i], foot[(i + 1) % n] - foot[i], up), [[Shapes.Trim(0, 0, 1, 0, 3 * i), Shapes.Trim(1, 0, 1, 1, 3 * ((i + 1) % n) + 2), Shapes.Trim(1, 1, 0, 1, 3 * i + 1, true), Shapes.Trim(0, 1, 0, 0, 3 * i + 2, true)]]));
        for (var level = 0; level < 2; level++)
            faces.Add(new(Shapes.Flat(up * level, new(size, 0, 0), new(0, size, 0)), [[.. Enumerable.Range(0, n).Select(i => Shapes.Trim(foot[i].X / size, foot[i].Y / size, foot[(i + 1) % n].X / size, foot[(i + 1) % n].Y / size, 3 * i + level))]]));
        return new([.. edges], [.. faces]);
    }

    /// <summary>A sheet that stands on the line from the origin to (x, y).</summary>
    private static BodyData Sheet(double x, double y, double high)
    {
        Vector3 a = default, b = new(x, y, 0), up = new(0, 0, high); Vector3[] corner = [a, b, b + up, a + up];
        return new([.. Enumerable.Range(0, 4).Select(i => Shapes.Edge(Shapes.Line(corner[i], corner[(i + 1) % 4])))],
            [new(Shapes.Flat(a, b, up), [[Shapes.Trim(0, 0, 1, 0, 0), Shapes.Trim(1, 0, 1, 1, 1), Shapes.Trim(1, 1, 0, 1, 2), Shapes.Trim(0, 1, 0, 0, 3)]])]);
    }

    private static readonly BodyData[] Bodies =
    [
        Block(300, 200, 600), Block(1000, 100, 1400), Block(80, 80, 1200), Shapes.Cylinder(90, 700).Body, Shapes.Cylinder(40, 1500).Body, Shapes.Sphere(150).Body,
        Shapes.Cone(120, 400).Body, Shapes.Torus(200, 50).Body, Shapes.Plate().Body, Sheet(500, 200, 900), Shapes.Wavy().Body,
        Prism([new(0, 0, 0), new(600, 0, 0), new(600, 150, 0), new(150, 150, 0), new(150, 500, 0), new(0, 500, 0)], 1300),
        new([Shapes.Edge(Shapes.Circle(160, 0))], []), new([Shapes.Edge(Shapes.Line(new(0, 0, 0), new(700, 300, 500)))], []),
    ];
    /// <summary>Mesh objects, whose faces share no vertices with each other: a block, a ball, a plate with holes, a waving sheet on a slope and a pipe without ends.</summary>
    private static readonly ObjectShape[] Meshes = [.. new[] { Bodies[0], Bodies[5], Bodies[8], Towards(new(.3, .2, 1)).Moved(Bodies[10]), Bodies[3] with { Faces = Bodies[3].Faces[..1] } }.Select(b => AsMesh(b))];
    private static readonly ObjectShape[] Kinds = [.. Bodies.Select(b => Shape(b)), .. Meshes];

    private static ObjectShape AsMesh(BodyData body, double mesh = 5)
    {
        var points = new List<double>(); var triangles = new List<int>();
        foreach (var face in BodyMesher.Mesh([body], mesh, new())[0].Faces)
        {
            var known = new Dictionary<(double, double, double), int>();
            foreach (var i in face.Triangles)
            {
                var p = (face.Points[3 * i], face.Points[3 * i + 1], face.Points[3 * i + 2]);
                if (!known.TryGetValue(p, out var at)) { known.Add(p, at = points.Count / 3); points.AddRange([p.Item1, p.Item2, p.Item3]); }
                triangles.Add(at);
            }
        }
        return ObjectShape.Of([.. points], [.. triangles], .0175);
    }

    /// <summary>Things on a grid, so that many touch, stand in a row or share an edge, and a few anywhere. Some are of glass, and some the plane leaves alone.</summary>
    private static PlacedShape Random(Random random)
    {
        var shape = Kinds[random.Next(Kinds.Length)]; double On(int cells, double size) => random.Next(-cells, cells + 1) * size;
        return new(shape, random.Next(4) == 0
            ? At(random.NextDouble() * 2000 - 1000, random.NextDouble() * 2000 - 1000, random.NextDouble() * 1200 - 200, random.NextDouble() * 6, random.Next(2) == 0)
            : At(On(5, 200), On(5, 200), On(2, 300), On(4, Math.PI / 2), random.Next(3) == 0), Clear: random.Next(10) == 0, Whole: random.Next(10) == 0);
    }

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 6)];

    /// <summary>Every kind of change: one thing moves, goes or comes, several at once, or all goes back to how it was.</summary>
    [Theory, MemberData(nameof(Seeds))]
    public void AChangedDrawingIsAsOneFromScratch(int seed)
    {
        var random = new Random(seed); var view = Views[seed % Views.Length]; var scene = Enumerable.Range(0, 60).Select(_ => Random(random)).ToList(); var start = scene.ToArray();
        var drawing = KeptDrawing.Draw(scene, view, null, 4); var moved = 0;
        for (var edit = 0; edit < 12; edit++)
        {
            switch (random.Next(6))
            {
                case 0: scene.RemoveAt(random.Next(scene.Count)); break;
                case 1: scene.Insert(random.Next(scene.Count + 1), Random(random)); break;
                case 2: for (var i = 0; i < 5; i++) scene[random.Next(scene.Count)] = Random(random); break;
                case 3 when edit > 5: scene = [.. start]; break;
                case 4: var g = random.Next(scene.Count); scene[g] = scene[g] with { Clear = !scene[g].Clear }; break;
                default: var k = random.Next(scene.Count); scene[k] = scene[k] with { Place = At(random.Next(-5, 6) * 200, random.Next(-5, 6) * 200, random.Next(-2, 3) * 300, 0) }; break;
            }
            drawing = KeptDrawing.Draw(scene, view, drawing, 4); moved += drawing.Triangles;
            Same(KeptDrawing.Draw(scene, view, null, 4), drawing);
        }
        Assert.True(moved > 0);
    }

    [Fact]
    public void ClosedObjectsLookOut()
    {
        foreach (var (shape, volume) in new[] { (Kinds[0], 300 * 200 * 600d), (Kinds[3], Math.PI * 90 * 90 * 700), (Kinds[5], Math.PI * 4 / 3 * 150 * 150 * 150), (Kinds[7], 2 * Math.PI * Math.PI * 200 * 50 * 50), (Kinds[8], 12 * (1e6 - 100 * Math.PI * 400)) })
        {
            Assert.True(shape.Closed); Assert.Equal([true], shape.Solid); double sum = 0;
            Vector3 P(int corner) { var i = 3 * shape.Corners[corner]; return new(shape.Points[i], shape.Points[i + 1], shape.Points[i + 2]); }
            for (var t = 0; t < shape.Triangles; t++) sum += P(3 * t).Dot(P(3 * t + 1).Cross(P(3 * t + 2))) / 6;
            Assert.InRange(sum / volume, .97, 1.03);
        }
        Assert.All(new[] { 6, 9, 10, 12, 13 }, i => Assert.False(Kinds[i].Closed || Kinds[i].Solid.Contains(true))); // a cone without a foot, two sheets and two curves
        // A block within a block is a hollow.
        var outer = Block(500, 500, 500); var inner = Shapes.Moved(Block(100, 100, 100), 1, new(200, 200, 200)); var edges = outer.Edges.Length;
        var hollow = Shape(new([.. outer.Edges, .. inner.Edges], [.. outer.Faces, .. inner.Faces.Select(f => f with { Loops = [.. f.Loops.Select(l => l.Select(t => t with { Edge = t.Edge + edges }).ToArray())] })]));
        Assert.Equal([250000d, -10000], Loops(hollow, At(0, 0, 750), Plan).Select(Area).Order().Reverse());
    }

    [Theory, InlineData(false), InlineData(true)]
    public void TheMaterialOfACutLiesOnTheLeft(bool mirror)
    {
        var loops = Loops(Kinds[8], At(0, 0, 995, .3, mirror), Plan); Assert.Equal(101, loops.Length); Assert.All(loops, l => Assert.True(l.Closed));
        Assert.Equal(1e6, loops.Max(Area), 3); Assert.Equal(-100 * Math.PI * 400, loops.Where(l => Area(l) < 0).Sum(Area), 100 * 100d); // the holes are polygons
        Assert.Single(loops, l => Area(l) > 0);
    }
    private static CutLoop[] Loops(ObjectShape shape, Affine place, DrawnView view) => [.. KeptDrawing.Draw([new(shape, place)], view, null, 1).Objects[0].InView!.Regions.SelectMany(r => r.Loops)];
    private static double Area(CutLoop l) { var p = l.Points; double a = 0; for (int i = 0, k = p.Length - 2; i < p.Length; k = i, i += 2) a += (p[k] * p[i + 1] - p[i] * p[k + 1]) / 2; return a; }

    [Fact]
    public void TheRoundSideOfAPostIsDrawnWhereItTurnsAway()
    {
        var post = KeptDrawing.Draw([new(Kinds[4], Affine.Identity)], Front with { Mesh = .01, Hidden = false }, null, 1).Objects[0]; // the triangles are coarse, the outline is not
        // One of both sides is the seam.
        var folds = post.InView!.Strokes.Where(s => s.Role == StrokeRole.Fold || s.Role == StrokeRole.Outline && post.Shape.Edges[s.Edge].Kind == EdgeKind.Seam).ToArray(); Assert.Equal(2, folds.Length);
        Assert.All(folds, f => { Assert.Equal(1500, f.Length, 1e-6); for (var i = 0; i < f.Points.Length; i += 3) Assert.Equal(40, Math.Abs(f.Points[i]), 1e-3); });
        // With both ends: the seam, and the edges that turn away, are not drawn.
        Assert.Equal(2 * 1500 + 2 * 80, Drawn(post, true), 1);
    }

    /// <summary>At its poles the surface has no direction of its own. Far out, rounding would give it a false one.</summary>
    [Theory] [InlineData(0)] [InlineData(1e6)]
    public void ABallIsOneCircleFromEverySide(double far)
    {
        var ball = Shape(At(far, far, far).Moved(Shapes.Sphere(150).Body)); Assert.Contains(ball.Edges, e => e.Kind == EdgeKind.Seam); Assert.DoesNotContain(ball.Edges, e => e.Kind == EdgeKind.Sharp);
        foreach (var view in new[] { Top, Front, Corner })
        {
            var drawn = KeptDrawing.Draw([new(ball, Affine.Identity)], view, null, 1).Objects[0];
            Assert.Equal(300 * Math.PI, Drawn(drawn, true), 1d); Assert.Equal(0, Drawn(drawn, false), 1e-6);
        }
    }

    /// <summary>At its tip the surface looks every way at once. Both outlines end there, wherever they begin. Unturned, one of them is the seam.</summary>
    [Theory] [InlineData(0)] [InlineData(.3)] [InlineData(2)]
    public void AConeHasTwoOutlinesAndNoSeam(double turn)
    {
        var cone = Shape(Shapes.Cone(120, 400).Body, .01); Assert.Equal([EdgeKind.Seam, EdgeKind.Sharp], cone.Edges.Select(e => e.Kind).Order().Reverse());
        var seen = KeptDrawing.Draw([new(cone, At(0, 0, 0, turn))], Front with { Mesh = .01 }, null, 1).Objects[0]; var sides = seen.InView!.Strokes.Where(s => Math.Max(s.Points[1], s.Points[^2]) > 1).ToArray(); Assert.Equal(2, sides.Length);
        Assert.All(sides, s => { var p = s.Points; Assert.True(s.Role is StrokeRole.Fold or StrokeRole.Outline); Assert.Equal(6, p.Length); Assert.Equal(400, Math.Max(p[1], p[4]), 1e-3); Assert.Equal(120, Math.Max(Math.Abs(p[0]), Math.Abs(p[3])), .01); });
        Assert.Equal(2 * Math.Sqrt(120 * 120 + 400 * 400) + 240, Drawn(seen, true), .1);
    }

    /// <summary>The far half of both ends lies right under the near one. At the sides the line turns back on itself.</summary>
    [Fact]
    public void APipeSeenFromTheSideHasNoHiddenLines()
    {
        for (var n = 0; n < 200; n++)
        {
            double radius = 20 + n * .3; var body = Shapes.Cylinder(radius, 500).Body; // turned about itself, so that the corners of its polygons are anywhere
            var pipe = KeptDrawing.Draw([new(ObjectShape.Of(body, BodyMesher.Mesh([body], .1, new())[0], .0175), At(0, 0, 0, n))], Front with { Mesh = .1 }, null, 1).Objects[0];
            Assert.Equal(1000 + 4 * radius, Drawn(pipe, true), .5);
            foreach (var (stroke, drawn) in pipe.InView!.Strokes.Zip(pipe.Drawn)) foreach (var d in drawn) if (!d.Visible) Assert.True(Stroke.IsPlace(stroke.Part(d.From, d.To, out _), .2), $"{n}: {stroke.Role} {d}"); // tolerance and mesh
        }
    }

    /// <summary>The far half of its upper and lower outline lies right behind the near one.</summary>
    [Fact]
    public void ARingSeenFromItsSideIsDrawnOnce()
    {
        var ring = KeptDrawing.Draw([new(Shape(Bodies[7], .1), Affine.Identity)], Front with { Mesh = .1 }, null, 1).Objects[0];
        Assert.Equal(800 + 100 * Math.PI, Drawn(ring, true), 30d); Assert.Equal(100 * Math.PI, Drawn(ring, false), 30d); // the inner halves of both ends are hidden
    }

    /// <summary>Its two straight outlines touch the rim, which goes on there.</summary>
    [Fact]
    public void ALineThatTouchesACircleDoesNotOpenIt()
    {
        var post = KeptDrawing.Draw([new(Kinds[3], Affine.Identity)], Corner, null, 1).Objects[0]; var seen = post.InView!; Assert.Equal(2, seen.Strokes.Count(s => s.Role == StrokeRole.Fold));
        var rim = seen.Strokes.Where(s => s.Edge >= 0).MaxBy(s => s.Near)!.Edge; // the upper one
        Assert.All(seen.Strokes.Zip(post.Drawn).Where(s => s.First.Edge == rim), s => { var one = Assert.Single(s.Second); Assert.True(one.Visible); Assert.Equal(1, one.To - one.From, 1e-9); });
    }

    /// <summary>Also on a face that looks the other way than its surface.</summary>
    [Fact]
    public void EachCornerOfARoundFaceKnowsItsPlaceOnTheSurface()
    {
        BodyData Turned(BodyData b) => b with { Faces = [.. b.Faces.Select(f => f with { Surface = f.Surface with { Points = [.. f.Surface.Points.Chunk(4 * f.Surface.CountV).AsEnumerable().Reverse().SelectMany(p => p)], KnotsU = [.. f.Surface.KnotsU.AsEnumerable().Reverse().Select(k => f.Surface.KnotsU[0] + f.Surface.KnotsU[^1] - k)] },
            Loops = [.. f.Loops.Select(l => l.Select(t => t with { Curve = t.Curve with { Points = [.. t.Curve.Points.Select((p, i) => i % 3 == 0 ? (f.Surface.KnotsU[0] + f.Surface.KnotsU[^1]) * t.Curve.Points[i + 2] - p : p)] } }).ToArray())] })] };
        var turned = new int[2];
        foreach (var body in Bodies.Concat(Bodies.Select(Turned)))
        {
            var shape = Shape(body);
            foreach (var face in shape.Faces)
            {
                if (face.Data is not { } data || face.Mesh is not { } mesh) { Assert.False(face.Round); continue; }
                Assert.Equal(3 * face.Count, mesh.Triangles.Length); turned[face.Turned ? 1 : 0]++;
                for (var i = 0; i < mesh.Triangles.Length; i++)
                {
                    int a = mesh.Triangles[i], c = 3 * shape.Corners[3 * face.First + i]; var on = Shapes.At(data.Surface, mesh.Parameters[2 * a], mesh.Parameters[2 * a + 1]);
                    Assert.InRange((on - new Vector3(shape.Points[c], shape.Points[c + 1], shape.Points[c + 2])).Length, 0, .751 * Mesh);
                }
            }
        }
        Assert.DoesNotContain(0, turned);
    }

    /// <summary>As in Rhino: an edge where neighbours do not share their vertices, otherwise only the outline.</summary>
    [Fact]
    public void AMeshHasEdgesWhereItsFacesShareNoVertices()
    {
        static ObjectShape Welded(BodyData body, double angle = .0175)
        {
            var known = new Dictionary<(double, double, double), int>(); var points = new List<double>();
            var triangles = BodyMesher.Mesh([body], 1, new())[0].Faces.SelectMany(f => f.Triangles.Select(i => (f.Points[3 * i], f.Points[3 * i + 1], f.Points[3 * i + 2]))).Select(p =>
            { if (!known.TryGetValue(p, out var at)) { known.Add(p, at = points.Count / 3); points.AddRange([p.Item1, p.Item2, p.Item3]); } return at; }).ToArray();
            return ObjectShape.Of([.. points], triangles, angle);
        }
        static KeptDrawing.Item In(DrawnView view, ObjectShape shape) => KeptDrawing.Draw([new(shape, Affine.Identity)], view, null, 1).Objects[0];
        static double Seen(ObjectShape shape, DrawnView view, bool visible) => Drawn(In(view, shape), visible);
        foreach (var view in new[] { Top, Front, Corner, Plan with { Cut = 300 } })
            foreach (var visible in new[] { true, false }) Assert.Equal(Seen(Kinds[0], view, visible), Seen(Kinds[14], view, visible), 1e-6);
        // Only its outline, and that is a hexagon.
        var block = Welded(Bodies[0]); Assert.Equal([true], block.Solid); Assert.Empty(block.Edges); Assert.Equal(0, Seen(block, Corner, false), 1e-6);
        Assert.Equal(In(Corner, Kinds[0]).InView!.Strokes.Where(s => s.Role == StrokeRole.Outline).Sum(s => s.Length), In(Corner, block).InView!.Strokes.Sum(s => s.Length), 1e-6);
        Assert.Equal(300 * Math.PI, Seen(Welded(Bodies[5]), Corner, true), 3d); Assert.Equal(0, Seen(Welded(Bodies[5]), Corner, false), .1);
        // A sheet ends at its border, and shows it.
        var sheet = Welded(Bodies[9]); Assert.False(sheet.Closed); Assert.Single(sheet.Edges); Assert.Equal(Seen(Kinds[9], Corner, true), Seen(sheet, Corner, true), 1e-6);
    }

    [Fact]
    public void APointIsSeenOrNot()
    {
        var point = ObjectShape.Of(50, 60, 100); bool? Seen(DrawnView view, params PlacedShape[] above)
        {
            var drawing = KeptDrawing.Draw([new(point, Affine.Identity), .. above], view, null, 1); if (drawing.Objects[0].InView is not { } seen) return null;
            Assert.Equal(StrokeRole.Point, Assert.Single(seen.Strokes).Role); return Assert.Single(drawing.Objects[0].Drawn).Any(s => s.Visible);
        }
        Assert.True(Seen(Top)); Assert.False(Seen(Top, new PlacedShape(Kinds[0], Affine.Identity))); Assert.True(Seen(Top, new PlacedShape(Kinds[0], At(0, 0, -600)))); // on top of a block
        Assert.Null(Seen(Plan with { Cut = 90 })); Assert.Null(Seen(Plan with { X0 = 60 })); Assert.True(Seen(Plan, new PlacedShape(Kinds[1], At(0, 200, 0))));
        // What hid it is moved away.
        var before = KeptDrawing.Draw([new(point, Affine.Identity), new(Kinds[0], Affine.Identity)], Top, null, 1); var after = KeptDrawing.Draw([new(point, Affine.Identity), new(Kinds[0], At(200, 0, 0))], Top, before, 1);
        Assert.DoesNotContain(before.Objects[0].Drawn[0], s => s.Visible); Assert.Contains(after.Objects[0].Drawn[0], s => s.Visible); Assert.Equal(2, after.Changed); // one went, one came
    }

    /// <summary>Seen from above it is one line, and that is the cut's.</summary>
    [Theory] [InlineData(-Infinite, false)] [InlineData(200, false)] [InlineData(200, true)]
    public void AnUprightSheetIsOneCutLine(double far, bool farLines)
    {
        var sheet = KeptDrawing.Draw([new(Kinds[9], Affine.Identity)], Top with { Cut = 500, Far = far, FarLines = farLines }, null, 1).Objects[0]; // it stands from 0 to 900
        var region = Assert.Single(sheet.InView!.Regions); Assert.Equal(0, region.Area); var line = Assert.Single(region.Loops); Assert.False(line.Closed);
        Assert.Equal([0, 0, 500, 200], line.Points.Select(v => Math.Round(v, 6))); Assert.Equal(0, Drawn(sheet, true) + Drawn(sheet, false), 1e-6);
    }

    /// <summary>In a sheet of two faces each may look its own way. Nothing turns away between them.</summary>
    [Fact]
    public void FacesOfASheetLookTheSameWay()
    {
        Vector3 x = new(300, 0, 0), y = new(0, 200, 0); var corner = new[] { default, x, x * 2, x * 2 + y, x + y, y }; EdgeData Line(int a, int b) => Shapes.Edge(Shapes.Line(corner[a], corner[b]));
        TrimData[][] Around(params (int Edge, bool Back)[] e) => [[Shapes.Trim(0, 0, 1, 0, e[0].Edge, e[0].Back), Shapes.Trim(1, 0, 1, 1, e[1].Edge, e[1].Back), Shapes.Trim(1, 1, 0, 1, e[2].Edge, e[2].Back), Shapes.Trim(0, 1, 0, 0, e[3].Edge, e[3].Back)]];
        FaceData left = new(Shapes.Flat(default, x, y), Around((0, false), (1, false), (2, false), (6, false)));
        foreach (var right in new FaceData[] { new(Shapes.Flat(x, x, y), Around((3, false), (4, false), (5, false), (1, true))), new(Shapes.Flat(x + y, x, y * -1), Around((5, true), (4, true), (3, true), (1, false))) })
        {
            var shape = Shape(new([Line(0, 1), Line(1, 4), Line(4, 5), Line(1, 2), Line(2, 3), Line(3, 4), Line(5, 0)], [left, right])); Assert.False(shape.Closed); Assert.Equal(EdgeKind.Smooth, shape.Edges[1].Kind);
            var drawn = KeptDrawing.Draw([new(shape, Affine.Identity)], Top, null, 1).Objects[0]; Assert.DoesNotContain(drawn.InView!.Strokes, s => s.Edge == 1); Assert.Equal(1600, Drawn(drawn, true), 1e-6);
        }
    }

    [Fact]
    public void WhatTwoThingsShareIsDrawnOnce()
    {
        var block = Kinds[0]; // 300 x 200 x 600
        double Lines(DrawnView view, bool visible, params Affine[] places) => KeptDrawing.Draw([.. places.Select(p => new PlacedShape(block, p))], view, null, 1).Objects.Sum(o => Drawn(o, visible));
        Assert.Equal(1000, Lines(Top, true, At(0, 0, 0)), 1e-6); Assert.Equal(0, Lines(Top, false, At(0, 0, 0)), 1e-6); // its lower edges lie under the upper ones
        Assert.Equal(1000 + 800, Lines(Top, true, At(0, 0, 0), At(300, 0, 0)), 1e-6); // beside each other
        Assert.Equal(1000, Lines(Top, true, At(0, 0, 0), At(0, 0, 600)), 1e-6); // on top of each other
        Assert.Equal(2 * (300 + 1200) + 300, Lines(Front, true, At(0, 0, 0), At(0, 0, 600)), 1e-6);
        Assert.Equal(1000, Lines(Top, true, At(0, 0, 0), At(0, 0, 0)), 1e-6); // the same thing twice
        // Turned so little that no end leaves the other line by more than the mesh tolerance. The long edges of a longer block do, so both stay.
        Assert.Equal(1000, Lines(Top, true, At(0, 0, 0), At(0, 0, 600, .003)), 2d); Assert.Equal(0, Lines(Top, false, At(0, 0, 0), At(0, 0, 600, .003)), 2d);
        var longer = KeptDrawing.Draw([new(Kinds[1], At(0, 0, 0)), new(Kinds[1], At(0, 0, 1400, .003))], Top, null, 1).Objects; Assert.Equal(2200 + 1000, longer.Sum(o => Drawn(o, true)), 5d); Assert.Equal(1000, longer.Sum(o => Drawn(o, false)), 5d);
        // Round ones, turned so that their corners are in other places. Their circles are polygons.
        var posts = KeptDrawing.Draw([new(Kinds[3], At(0, 0, 0)), new(Kinds[3], At(0, 0, 700, 1))], Top, null, 1).Objects; Assert.Equal(180 * Math.PI, posts.Sum(o => Drawn(o, true)), 3d); Assert.Equal(0, posts.Sum(o => Drawn(o, false)), 1e-6);
        Assert.Equal(0, KeptDrawing.Draw([new(Kinds[3], At(0, 0, 700))], Plan, null, 1).Objects.Sum(o => Drawn(o, true) + Drawn(o, false)), 1e-6); // its foot lies under the cut
        // In a plan the cut wins, and the top of the lower one touches it from beside.
        var cut = KeptDrawing.Draw([new(block, At(0, 0, 700)), new(block, At(300, 0, 300))], Plan, null, 1);
        Assert.Equal(1000 - 200, Drawn(cut.Objects[1], true), 1e-6); Assert.Equal(0, Drawn(cut.Objects[0], true), 1e-6);
    }

    /// <summary>The parameter of a curve need not run evenly. This one is nearly straight for a long while, with its control points at very different distances.</summary>
    [Theory] [InlineData(.01)] [InlineData(1)] [InlineData(10)]
    public void ALineEndsAtItsPlaceOnTheCurve(double bend)
    {
        CurveData curve = new(3, 3, [0, 0, 0, 1, 1, 1, 2, 2, 2], [0, 0, 0, 1, 10, 0, 0, 1, 20, bend, 0, 1, 1000, 0, 0, 1, 1100, 0, 0, 1, 1100, 100, 0, 1, 1200, 100, 0, 1]);
        var wire = new PlacedShape(Shape(new([Shapes.Edge(curve)], []), .1), Affine.Identity); var view = Top with { Mesh = .1 };
        for (var x = 30; x < 1200; x += 60)
            // The right side of a block over it, or the left border of the view.
            foreach (var drawing in new[] { KeptDrawing.Draw([wire, new(Kinds[0], At(x - 300, -50, 100))], view, null, 1), KeptDrawing.Draw([wire], view with { X0 = x }, null, 1) })
            {
                var ends = new List<double>(); var item = drawing.Objects[0];
                foreach (var (stroke, drawn) in item.InView!.Strokes.Zip(item.Drawn))
                    foreach (var d in drawn)
                    {
                        var p = stroke.Part(d.From, d.To, out var at);
                        foreach (var end in new[] { 0, 1 })
                        {
                            var i = end * (p.Length - 3); var place = new Vector3(p[i], p[i + 1], p[i + 2]); var on = at is null ? place : Shapes.Places(stroke.Curve!, at[end * (at.Length - 1)], 2)[0];
                            Assert.InRange((on - place).Length, 0, .11); ends.Add(on.X);
                        }
                    }
                Assert.Contains(ends, e => Math.Abs(e - x) < .11);
            }
    }

    /// <summary>A railing seen from its end. Each line finds one that takes all of it, and need not remember the rest.</summary>
    [Fact]
    public void ThousandsOfLinesOnEachOtherAreOneAndTakeLittle()
    {
        const int n = 2000; PlacedShape Wire(double length, double z = 0) => new(Shape(new([Shapes.Edge(Shapes.Line(default, new(length, 0, 0)))], [])), At(0, 0, z));
        foreach (var make in new Func<int, PlacedShape>[] { _ => Wire(700), i => Wire(700, i), i => Wire(700 - i * .1) })
        {
            var wires = Enumerable.Range(0, n).Select(make).ToArray(); var before = GC.GetAllocatedBytesForCurrentThread();
            var drawing = KeptDrawing.Draw(wires, Top, null, 1); Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 50 << 20);
            Assert.Equal(700, drawing.Objects.Sum(o => Drawn(o, true)), 1e-6); Assert.Equal(0, drawing.Objects.Sum(o => Drawn(o, false)), 1e-6);
        }
    }
    internal static double Drawn(KeptDrawing.Item item, bool visible) => item.InView is not { } seen ? 0 : seen.Strokes.Zip(item.Drawn).Sum(s => s.Second.Where(d => d.Visible == visible).Sum(d =>
    { var p = s.First.Part(d.From, d.To, out _); double flat = 0; for (var i = 3; i < p.Length; i += 3) flat += Math.Sqrt((p[i] - p[i - 3]) * (p[i] - p[i - 3]) + (p[i + 1] - p[i - 2]) * (p[i + 1] - p[i - 2])); return flat; }));

    /// <summary>Its own far edges are seen through it. What something else hides of it stays hidden.</summary>
    [Fact]
    public void GlassHidesNothing()
    {
        double[] Lengths(DrawnView view, params PlacedShape[] scene) => [.. KeptDrawing.Draw(scene, view, null, 1).Objects.SelectMany(o => new[] { Math.Round(Drawn(o, true), 3), Math.Round(Drawn(o, false), 3) })];
        PlacedShape pane = new(Kinds[1], At(0, 0, 0), Clear: true), block = new(Kinds[0], At(300, 300, 0)); // 1000 x 100 x 1400 in front of 300 x 200 x 600
        var all = Lengths(Corner, pane); Assert.Equal(0, all[1]); Assert.Equal(Lengths(Corner, pane with { Clear = false }).Sum(), all[0], .01);
        // Their feet lie on one line, which the nearer one has.
        Assert.Equal([4800, 0, 1500, 0], Lengths(Front, pane, block)); Assert.Equal([4800, 0, 0, 1500], Lengths(Front, pane with { Clear = false }, block));
        Assert.Equal([4500, 0, 1800, 0], Lengths(Front, pane with { Place = At(0, 600, 0) }, block));
        Assert.Equal([0, 0, 700, 0], Lengths(Plan, pane with { Place = At(200, 300, 0) }, block)); // it is cut, and has no lid
    }

    /// <summary>What lies right of the middle is the mirror image of what lies left of it.</summary>
    [Fact]
    public void AMirroredSceneDrawsMirrored()
    {
        var random = new Random(7); var scene = Enumerable.Range(0, 40).Select(_ => Random(random)).ToArray(); var mirror = Affine.Identity with { Xx = -1 };
        foreach (var view in new[] { Top, Plan })
        {
            var one = KeptDrawing.Draw(scene, view, null, 4); var other = KeptDrawing.Draw([.. scene.Select(s => s with { Place = mirror.After(s.Place) })], view, null, 4);
            foreach (var visible in new[] { true, false }) Assert.Equal(one.Objects.Sum(o => Drawn(o, visible)), other.Objects.Sum(o => Drawn(o, visible)), .5);
            Assert.Equal(one.Objects.Sum(o => o.InView?.Regions.Sum(r => r.Area) ?? 0), other.Objects.Sum(o => o.InView?.Regions.Sum(r => r.Area) ?? 0), 1e-3);
        }
    }

    [Fact]
    public void ThreadsDoNotChangeTheDrawing()
    {
        var random = new Random(3); var scene = Enumerable.Range(0, 60).Select(_ => Random(random)).ToArray();
        Same(KeptDrawing.Draw(scene, Corner, null, 1), KeptDrawing.Draw(scene, Corner, null, 8));
    }

    private static void Same(KeptDrawing expected, KeptDrawing actual)
    {
        Assert.Equal(expected.Objects.Count, actual.Objects.Count);
        for (var i = 0; i < expected.Objects.Count; i++)
        {
            Stretch[][] a = expected.Objects[i].Drawn, b = actual.Objects[i].Drawn; Assert.Equal(a.Length, b.Length);
            for (var s = 0; s < a.Length; s++)
            {
                // Less than a thousandth of a millimetre apart. A part that is shorter may be missing.
                var length = expected.Objects[i].InView!.Strokes[s].Length; var least = 1e-3 / length;
                Stretch[] x = [.. a[s].Where(t => t.To - t.From > least)], y = [.. b[s].Where(t => t.To - t.From > least)];
                Assert.True(x.Length == y.Length && x.Zip(y).All(p => p.First.Visible == p.Second.Visible && Math.Abs(p.First.From - p.Second.From) < least && Math.Abs(p.First.To - p.Second.To) < least),
                    $"object {i}, line {s} ({expected.Objects[i].InView!.Strokes[s].Role}, {length:F1} long): {Text(x)} became {Text(y)}");
            }
        }
        static string Text(Stretch[] s) => string.Join(" ", s.Select(t => FormattableString.Invariant($"{t.From:F6}-{t.To:F6}{(t.Visible ? "" : "h")}")));
    }
}
