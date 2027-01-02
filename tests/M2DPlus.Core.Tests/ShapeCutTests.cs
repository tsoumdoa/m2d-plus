using System.Runtime.CompilerServices;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.SurfaceMeshing;
using M2DPlus.Core.Placement;
using Xunit;
using static M2DPlus.Core.Tests.SurfaceMeshingTests;
using Triangle = M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer.Triangle;

namespace M2DPlus.Core.Tests;

/// <summary>Where the plane cuts an object, as a drawing has it, checked against the exact shape. Each cut is drawn twice: as it is, and with the
/// object in a block that turns, mirrors and scales it. Lengths are in millimetres.</summary>
public sealed class ShapeCutTests
{
    private const double Tolerance = .1, Mesh = .1, Round = Mesh / 10, Endless = double.PositiveInfinity;
    /// <summary>With every edge, also those that are never seen. The plane is at 0.</summary>
    private static readonly DrawnView All = new(Affine.Identity, 0, -Endless, -Endless, -Endless, Endless, Endless, Tolerance, Mesh, 2.5 * Mesh, Hidden: true, Tangents: true, Seams: true);

    // ---- flat faces ----

    [Fact]
    public void ABoxGivesItsRectangle()
    {
        var cut = Cut(Solid(Box(0, 0, 0, 100, 60, 40)), Level(15)).InView!; var region = Assert.Single(cut.Regions); var loop = Assert.Single(region.Loops);
        Assert.Equal(6000, region.Area, 6); Assert.Equal(4, loop.Faces.Length); Assert.Equal(4, loop.Faces.Distinct().Count());
        Assert.Equal(4, cut.Strokes.Length); // around its foot. The upright edges are places.
    }

    /// <summary>A body that ends at the plane is seen from above, and one that stands on it keeps its foot. So do those that are a little off.</summary>
    [Theory, InlineData(0), InlineData(.05), InlineData(-.05)]
    public void WhatLiesInThePlaneIsSeen(double off)
    {
        // A solid, a mesh with an edge at every side, one without any, whose faces share their vertices, and one with edges around its front alone.
        int[] sides = [0, 1, 3, 0, 3, 2, 4, 5, 7, 4, 7, 6, 0, 1, 5, 0, 5, 4, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 3, 7, 1, 7, 5]; double[] P(int i) => [100 * (i & 1), 60 * (i >> 1 & 1), 40 * (i >> 2 & 1)];
        foreach (var box in new[] { Placed(Solid(Box(0, 0, 0, 100, 60, 40))), Placed([.. sides.SelectMany(P)], [.. Enumerable.Range(0, 36)]), Placed([.. Enumerable.Range(0, 8).SelectMany(P)], sides),
            Placed([.. Enumerable.Range(0, 16).SelectMany(P)], [.. sides.Select((v, i) => i is >= 12 and < 18 ? v + 8 : v)]) })
        {
            foreach (var height in new[] { 40, 0 })
            {
                var item = Cut(box, Level(height + off), All); var seen = item.InView!; Assert.Empty(seen.Regions);
                Assert.Equal(6000, seen.Triangles.Sum(Area), 6); Assert.All(seen.Triangles, t => Assert.Equal(-off, t.A.Z, 9));
                Assert.Equal(320, KeptDrawingTests.Drawn(item, true), 6); Assert.Equal(0, KeptDrawingTests.Drawn(item, false), 6);
            }
            Assert.Null(Cut(box, Level(-1), All).InView);
        }
        // The foot ends where the underside rises, however slowly.
        var boat = Cut(Solid(Along((0, 0), (100, 0), (200, .5), (200, 50), (0, 50))), Level(off), All with { Tangents = false }); Assert.Contains(boat.Shape.Edges, e => e.Kind == EdgeKind.Smooth);
        Assert.Equal(260, KeptDrawingTests.Drawn(boat, true), 6);
    }

    /// <summary>A step at the height of the plane is seen from above. What hangs over a stem is cut, and hides where it meets the stem.</summary>
    [Theory, InlineData(0), InlineData(1e-9), InlineData(-1e-9), InlineData(.04), InlineData(-.04)]
    public void StepsInThePlane(double off)
    {
        var step = Cut(Solid(Along((0, 0), (100, 0), (100, 50), (40, 50), (40, 90), (0, 90))), Level(50 + off));
        Assert.Equal(40 * 30, Assert.Single(step.InView!.Regions).Area, 6); Assert.Equal(60 + 30 + 60, KeptDrawingTests.Drawn(step, true), 6);

        var table = Cut(Solid(Along((30, 0), (70, 0), (70, 50), (100, 50), (100, 80), (0, 80), (0, 50), (30, 50))), Level(50 + off));
        Assert.Equal(100 * 30, Assert.Single(table.InView!.Regions).Area, 6); Assert.Equal(4, Assert.Single(table.InView.Regions[0].Loops).Faces.Length);
        Assert.Equal(0, KeptDrawingTests.Drawn(table, true), 6); Assert.Equal(30 + 30, KeptDrawingTests.Drawn(table, false), 6);
    }

    [Theory, InlineData(0), InlineData(1e-12), InlineData(-1e-12), InlineData(1e-9), InlineData(-1e-9), InlineData(1e-5), InlineData(-1e-5)]
    public void PlanesThroughEdgesAndCorners(double off)
    {
        var cube = Solid(Box(-50, -50, -50, 50, 50, 50)); double a = 100 * 100;
        void Is(BodyData body, Vector3 normal, double distance, double area, int corners)
        {
            foreach (var up in new[] { normal, -normal })
            {
                var region = Assert.Single(Cut(body, Across(up, up.Unit() * ((distance + off) * (up == normal ? 1 : -1)))).InView!.Regions);
                Assert.Equal(area, region.Area, .02); Assert.True(Math.Abs(off) > 1e-6 || region.Loops[0].Faces.Length == corners, $"{region.Loops[0].Faces.Length} corners");
            }
        }
        Is(cube, new(1, 1, 0), 0, a * Math.Sqrt(2), 4);                     // through two edges
        Is(cube, new(1, 1, 1), 0, a * 3 * Math.Sqrt(3) / 4, 6);             // through the middles of six
        Is(cube, new(1, 1, 1), 50 / Math.Sqrt(3), a * Math.Sqrt(3) / 2, 3); // through three corners
        Is(cube, new(1, 2, 0), 0, a * Math.Sqrt(5) / 2, 4);
        Is(cube, new(2, 1, 1), 0, a * Math.Sqrt(6) / 2, 4);                 // through two corners and two sides
        var ends = new Vector3[] { new(50, 0, 0), new(0, 50, 0), new(-50, 0, 0), new(0, -50, 0), new(0, 0, 50), new(0, 0, -50) };
        var octahedron = Solid([.. Enumerable.Range(0, 8).Select(i => new[] { new[] { ends[i % 4], ends[(i + 1) % 4], ends[4 + i / 4] } })]);
        Is(octahedron, new(0, 0, 1), 0, 5000, 4);                           // through four edges
        Is(octahedron, new(1, -1, 0), 0, 2500 * Math.Sqrt(2), 4);           // through two corners and two edges
        foreach (var touch in new[] { new Vector3(1, 1, 1), new(1, 1, 0) })
            Assert.Empty(Cut(cube, Across(touch, touch * 50 + touch.Unit() * off)).InView!.Regions);
    }

    [Fact]
    public void AHollowBodyHasAHole()
    {
        var hollow = Solid([.. Box(0, 0, 0, 100, 100, 100), .. Box(40, 40, 40, 60, 60, 60)]); CutRegion At(double height) => Assert.Single(Cut(hollow, Level(height)).InView!.Regions);
        Assert.Equal(2, At(50).Loops.Length); Assert.Equal(10000 - 400, At(50).Area, 6); Assert.Single(At(20).Loops);
        // Where the floor of the hollow lies in the plane one looks into it. Where its ceiling does, it is closed.
        Assert.Equal(2, At(40).Loops.Length); Assert.Single(At(60).Loops);
        // A body inside the hollow of another part is a region of its own.
        Assert.Equal([100, 9600], Cut(Solid([.. Box(0, 0, 0, 100, 100, 100), .. Box(40, 40, 40, 60, 60, 60), .. Box(45, 45, 45, 55, 55, 55)]), Level(50)).InView!.Regions.Select(r => Math.Round(r.Area, 6)).Order());
    }

    /// <summary>Where the border goes out and comes back the same way, Rhino makes no hatch of it.</summary>
    [Theory, InlineData(0), InlineData(1), InlineData(2), InlineData(3)]
    public void ASpikeInTheBorderIsLeftOut(int first)
    {
        (double X, double Z)[] outline = [(0, 0), (100, 0), (100, 40), (50.000004, 40), (50.000002, 40.13), (50, 40), (0, 40)]; outline = [.. outline[first..], .. outline[..first]];
        var region = Assert.Single(Cut(Solid(Along(outline)), Across(new(0, 1, 0), new(0, 15, 0))).InView!.Regions); Assert.Equal(4000, region.Area, 1e-3);
        var loop = Assert.Single(region.Loops); var p = loop.Points; for (var i = 0; i < p.Length; i += 2) Assert.DoesNotContain(Enumerable.Range(0, p.Length / 2).Where(k => 2 * k != i), k => Math.Abs(p[2 * k] - p[i]) + Math.Abs(p[2 * k + 1] - p[i + 1]) < 1e-3);
        Assert.InRange(loop.Faces.Length, 4, 5); Assert.Equal(40, p.Where((_, i) => i % 2 == 0).Max() - p.Where((_, i) => i % 2 == 0).Min(), 1e-3); // z runs to the right
    }

    [Fact]
    public void ASpikeOfManySidesIsLeftOut()
    {
        (double X, double Z)[] outline = [(0, 0), (100, 0), (100, 40), .. Enumerable.Range(0, 300).Select(k => (50.000004 - k * 1e-9, 40 + k * .1)), (50, 40), (0, 40)];
        var region = Assert.Single(Cut(Solid(Along(outline)), Across(new(0, 1, 0), new(0, 15, 0))).InView!.Regions); Assert.Equal(4000, region.Area, 1e-2); Assert.InRange(Assert.Single(region.Loops).Faces.Length, 4, 5);
    }

    /// <summary>Each of its sides lies close to what is left of the side across, but the taper is half a millimetre wide.</summary>
    [Theory, InlineData(1), InlineData(1200)]
    public void ALongTaperOfManySidesStays(int sides)
    {
        (double X, double Z)[] outline = [(0, 0), (100, 0), (100, 50), .. Enumerable.Range(0, sides + 1).Select(k => (1300 - 1200d * k / sides, 50 + .6 * k / sides)), (100, 100), (0, 100)];
        var region = Assert.Single(Cut(Solid(Along(outline)), Across(new(0, 1, 0), new(0, 15, 0))).InView!.Regions); Assert.Equal(10360, region.Area, .01);
        var x = Assert.Single(region.Loops).Points.Where((_, i) => i % 2 == 1).ToArray(); Assert.InRange(x.Max() - x.Min(), 1290, 1300.001);
    }

    [Fact]
    public void EachPartIsJudgedByItself()
    {
        // One is cut, one ends at the plane, one stands on it, one is above and one below.
        var seen = Cut(Solid([.. Box(0, 0, 0, 10, 10, 20), .. Box(20, 0, 0, 30, 10, 10), .. Box(40, 0, 10, 50, 10, 20), .. Box(60, 0, 12, 70, 10, 20), .. Box(80, 0, 0, 90, 10, 9)]), Level(10)).InView!;
        Assert.Equal(100, Assert.Single(seen.Regions).Area, 6); Assert.Equal([0, 100, 100, 0, 100, 100], Enumerable.Range(0, 6).Select(part => Math.Round(seen.Triangles.Where(t => t.Face / 6 == part).Sum(Area), 6)));
        // Parts that touch, or are in each other's way, are regions of their own.
        Assert.Equal([2000, 3000], Cut(Solid([.. Box(0, 0, 0, 50, 60, 40), .. Box(50, 10, 0, 100, 50, 40)]), Level(20)).InView!.Regions.Select(r => Math.Round(r.Area, 6)).Order());
        Assert.Equal([2400, 3000], Cut(Solid([.. Box(0, 0, 0, 50, 60, 40), .. Box(40, 10, 0, 100, 50, 40)]), Level(20)).InView!.Regions.Select(r => Math.Round(r.Area, 6)).Order());
    }

    /// <summary>A view of a room ends at its inner faces, or hardly beside them. There nothing of its walls is left, and its floor is seen up to the border.</summary>
    [Theory, InlineData(0), InlineData(1e-9), InlineData(-1e-9), InlineData(.05), InlineData(-.05)]
    public void AHollowThatEndsAtTheCropIsOpen(double beside)
    {
        var room = Solid([.. Box(0, 0, 0, 100, 80, 40), .. Box(20, 30, 10, 70, 60, 30)]);
        for (var sides = 1; sides < 16; sides++)
        {
            double At(int side, double border, double far) => (sides & side) > 0 ? border : far;
            var view = All with { X0 = At(1, 20 + beside, -10), X1 = At(2, 70 - beside, 110), Y0 = At(4, 30 + beside, -10), Y1 = At(8, 60 - beside, 90) }; var seen = Cut(room, Level(20), view).InView!;
            Assert.Equal((Math.Min(100, view.X1) - Math.Max(0, view.X0)) * (Math.Min(80, view.Y1) - Math.Max(0, view.Y0)) - 50 * 30, seen.Regions.Sum(r => r.Area), 1e-3 + 200 * Math.Abs(beside));
            Assert.Equal(sides switch { 15 => 0, 3 or 12 => 2, _ => 1 }, seen.Regions.Length); Assert.All(seen.Regions, r => Assert.Single(r.Loops));
        }
    }

    /// <summary>The lines of parts that overlap cross each other. What the crop leaves open of one is not closed with the other, and a hole stays in its own.</summary>
    [Fact]
    public void PartsThatOverlapAreCroppedOneByOne()
    {
        double[] Areas(BodyData body, DrawnView view) => [.. Cut(body, Level(20), view).InView!.Regions.Select(r => Math.Round(r.Area, 6)).Order()];
        var crossed = Solid([.. Box(0, 0, 0, 100, 100, 40), .. Box(-50, 20, -10, 200, 80, 50)]); var half = All with { X0 = 50, X1 = 300, Y0 = -50, Y1 = 150 };
        Assert.Equal([10000, 15000], Areas(crossed, All)); Assert.Equal([5000, 9000], Areas(crossed, half));
        // A tube with a post in it that is a little thicker than the opening.
        foreach (var (low, high) in new[] { (-10, 50), (5, 35) })
        { var tube = Solid([.. Tube(0, 30, 0, 40), .. Box(25, 25, low, 75, 75, high)]); Assert.Equal([2500, 10000 - 1600], Areas(tube, All)); Assert.Equal([1250, 5000 - 800], Areas(tube, half)); }
        // In a frame a pane that fills the opening, a bar whose ends are in the frame, and a cushion that sinks into one side. Whichever face comes first, none of them is a hollow.
        foreach (var (part, area) in new[] { (Box(30, 30, 5, 70, 70, 35), 1600), (Box(20, 45, 5, 80, 55, 35), 600), (Box(20, 40, 5, 50, 60, 35), 600) })
            for (var first = 0; first < 6; first++) Assert.Equal([area, 10000 - 1600], Areas(Solid([.. Tube(0, 30, 0, 40), .. part[first..], .. part[..first]]), All));
        // Here the middle of every triangle of the bar lies in the frame. A mesh says in which way its faces look, so there a post may also be all in it.
        Assert.Equal([700, 10000 - 400], Areas(Solid([.. Tube(0, 40, 0, 40), .. Box(15, 45, 5, 85, 55, 35)]), All));
        foreach (var (part, area) in new[] { (Box(15, 45, 5, 85, 55, 35), 700), (Box(10, 10, 5, 30, 30, 35), 400), (Box(0, 0, 0, 30, 30, 35), 900) })
            foreach (var turned in new[] { false, true })
                Assert.Equal([area, 10000 - 400], Cut(Placed([.. Facets(Tube(0, 40, 0, 40), turned), .. Facets(part, turned)]), Level(20), All).InView!.Regions.Select(r => Math.Round(r.Area, 6)).Order());
        Assert.Equal(10000 - 400 - 400, Assert.Single(Cut(Placed([.. Facets(Tube(0, 40, 0, 40), false), .. Facets(Box(10, 10, 5, 30, 30, 35), true)]), Level(20), All).InView!.Regions).Area, 6);
    }

    /// <summary>A frame with a hollow that runs around in it. The opening belongs to the inner wall, and not to the outer one.</summary>
    [Fact]
    public void AnOpeningBelongsToTheWallAroundIt()
    {
        var frame = Solid([.. Tube(0, 40, 0, 40), .. Tube(10, 30, 5, 35)]); double outer = 100 * 100 - 80 * 80, inner = 40 * 40 - 20 * 20;
        foreach (var (view, part) in new[] { (All, 1d), (All with { X0 = 50, X1 = 300, Y0 = -50, Y1 = 150 }, .5), (All with { X0 = 50, X1 = 300, Y0 = 50, Y1 = 150 }, .25) })
            Assert.Equal([inner * part, outer * part], Cut(frame, Level(20), view).InView!.Regions.Select(r => Math.Round(r.Area, 6)).Order());
        Assert.Equal(outer + inner + 80 * 80 - 40 * 40, Assert.Single(Cut(frame, Level(2)).InView!.Regions).Area, 6);
    }

    /// <summary>The hollow of a part stays its own, whatever else of the object is around it.</summary>
    [Fact]
    public void AHollowBelongsToTheSmallestPartAroundIt()
    {
        double[] Areas(params (Vector3[][][] Faces, bool Turned)[] parts) => [.. Cut(Placed([.. parts.SelectMany(p => Facets(p.Faces, p.Turned))]), Level(20), All).InView!.Regions.Select(r => Math.Round(r.Area, 6)).Order()];
        var pipe = new[] { (Box(3, 47, 17, 97, 53, 23), false), (Box(5, 48, 18, 95, 52, 22), true) }; const double ofPipe = 94 * 6 - 90 * 4;
        Assert.Equal([ofPipe, 10000], Areas([.. pipe, (Box(0, 0, 0, 100, 100, 40), false)])); // in a wall
        Assert.Equal([ofPipe, 10000 - 100], Areas([.. pipe, (Tube(0, 45, 0, 40), false)])); // through an opening
        Assert.Equal([ofPipe, 120 * 120 - 10000], Areas([.. pipe, (Box(-10, -10, -10, 110, 110, 50), false), (Box(0, 0, 0, 100, 100, 40), true)])); // in a hollow
    }

    /// <summary>A hollow in a mesh stays one far from the origin, whichever corner comes first, when a triangle looks the wrong way, and inside out.</summary>
    [Theory, InlineData(0), InlineData(1e6), InlineData(8e7)]
    public void AHollowInAMeshStaysOne(double far)
    {
        Vector3[] outer = [.. Facets(Box(0, 0, 0, 3200, 6400, 2000), false)];
        foreach (var inner in Orders([.. Facets(Box(320, 640, 250, 2880, 5760, 1750), true)])) IsOneHollow([.. inner.Concat(outer).Select(p => p + new Vector3(far, far, 0))], 3200 * 6400 - 2560 * 5120);
    }

    /// <summary>The first place that is looked at lies right under a corner of the lid, or as near to it as numbers get.</summary>
    [Theory, InlineData(0, 0), InlineData(-900, 7e5), InlineData(2.6e9, 5.6e9)]
    public void AHollowRightUnderACornerStaysOne(double farX, double farY)
    {
        Vector3[] Far(IEnumerable<Vector3> points) => [.. points.Select(p => p + new Vector3(farX, farY, 0))]; const double size = 20000;
        Vector3[] walls = Far(Facets(Box(0, 0, 0, size, size, 2000), false).Chunk(3).Where(t => t.Any(p => p.Z < 2000)).SelectMany(t => t)), lid = Far([new(0, 0, 2000), new(size, 0, 2000), new(size, size, 2000), new(0, size, 2000)]);
        foreach (var inner in Orders(Far(Facets(Box(7952, 9488, 250, 13072, 14608, 1750), true))))
            foreach (var (b, c) in new[] { (inner[1], inner[2]), (inner[2], inner[1]) })
                for (var beside = 0; beside < 9; beside++)
                {
                    var at = inner[0] * (1 - .3 - .1) + b * .3 + c * .1; var corner = new Vector3(Beside(at.X, beside % 3), Beside(at.Y, beside / 3), 2000);
                    IsOneHollow([.. inner, .. Enumerable.Range(0, 4).SelectMany(k => new[] { lid[k], lid[(k + 1) % 4], corner }), .. walls], size * size - 5120 * 5120);
                }

        static double Beside(double v, int way) => way == 0 ? v : way == 1 ? Math.BitIncrement(v) : Math.BitDecrement(v);
    }

    /// <summary>The same triangles with each one first, starting at each corner, and then the wrong way round.</summary>
    private static IEnumerable<Vector3[]> Orders(Vector3[] facets)
    {
        for (var first = 0; first < facets.Length; first += 3)
            for (var turn = 0; turn < 6; turn++)
            {
                Vector3[] t = facets[first..(first + 3)], begin = turn < 3 ? [t[turn], t[(turn + 1) % 3], t[(turn + 2) % 3]] : [t[turn - 3], t[(turn - 1) % 3], t[(turn - 2) % 3]];
                yield return [.. begin, .. facets[..first], .. facets[(first + 3)..]];
            }
    }

    /// <summary>As given and inside out, with separate vertices and with shared ones.</summary>
    private static void IsOneHollow(Vector3[] all, double area)
    {
        foreach (var facets in new[] { all, [.. all.Chunk(3).SelectMany(Enumerable.Reverse)] })
        {
            var number = new Dictionary<Vector3, int>(); foreach (var p in facets) number.TryAdd(p, number.Count);
            foreach (var (vertices, triangles) in new (IEnumerable<Vector3>, int[])[] { (facets, [.. Enumerable.Range(0, facets.Length)]), (number.Keys, [.. facets.Select(p => number[p])]) })
            {
                var shape = ObjectShape.Of([.. vertices.SelectMany(p => new[] { p.X, p.Y, p.Z })], triangles, .0175);
                var region = Assert.Single(KeptDrawing.Draw([new(shape, Affine.Identity)], All with { Cut = 1000 }, null, 1).Objects[0].InView!.Regions);
                Assert.Equal(area, region.Area, 1); Assert.Equal(2, region.Loops.Length);
            }
        }
    }

    /// <summary>Solids with openings and hollows that cross, touch and sit in each other, all in one object, and a crop that often runs along their sides. A
    /// place is in a region when one of them has material there.</summary>
    [Theory, InlineData(1, false), InlineData(2, false), InlineData(3, true), InlineData(4, true)]
    public void AnyBodiesInOneObject(int seed, bool mesh)
    {
        var random = new Random(seed); var (checkedPlaces, filled) = (0, 0); double Side() => mesh ? 5 * random.Next(0, 13) : 10 * random.Next(-3, 14); // those of a mesh often sit wholly in each other
        for (var run = 0; run < 60; run++)
        {
            var bodies = new List<(Vector3[][][] Faces, Vector3[][][] Hollow, Func<Vector3, double, bool> Within, double Wall)>();
            for (var n = random.Next(1, 5); n > 0; n--)
            {
                double low = 5 * random.Next(0, 3), high = 25 + 5 * random.Next(0, 4); const double wall = 3; var hollow = random.Next(mesh ? 2 : 3) == 0 && high - low > 20; static bool In(double v, double a, double b) => v > a && v < b;
                if (random.Next(3) == 0)
                {
                    double beside = 10 * random.Next(0, 3), opening = Math.Min(45, beside + 10 * random.Next(1, 5)), x = Side() - 50, y = Side() - 50; bool Square(Vector3 p, double at) => In(p.X - x, at, 100 - at) && In(p.Y - y, at, 100 - at);
                    Vector3[][][] Here(Vector3[][][] faces) => [.. faces.Select(f => f.Select(l => l.Select(p => p + new Vector3(x, y, 0)).ToArray()).ToArray())];
                    bodies.Add((Here(Tube(beside, opening, low, high)), hollow ? Here(Tube(beside + wall, opening - wall, low + wall, high - wall)) : [], (p, by) => In(p.Z, low + by, high - by) && Square(p, beside + by) && !Square(p, opening - by), hollow ? wall : 1000));
                }
                else
                {
                    double x = Side(), y = Side(), x1 = x + 10 * random.Next(1, mesh ? 5 : 8), y1 = y + 10 * random.Next(1, mesh ? 5 : 8);
                    bodies.Add((Box(x, y, low, x1, y1, high), hollow ? Box(x + wall, y + wall, low + wall, x1 - wall, y1 - wall, high - wall) : [], (p, by) => In(p.X, x + by, x1 - by) && In(p.Y, y + by, y1 - by) && In(p.Z, low + by, high - by), hollow ? wall : 1000));
                }
            }
            // Two that share a side of a triangle are an open object. What lies all within another solid is a hollow there, unless it is all in the hollow
            // of that. Only a mesh says in which way it looks.
            IEnumerable<Vector3> Sides(Vector3[][][] faces) => Facets(faces, false).Chunk(3).SelectMany(t => new[] { t[0] + t[1], t[1] + t[2], t[2] + t[0] }).Distinct();
            Vector3[] Places(Vector3[][][] faces) => [.. Facets(faces, false).Chunk(3).SelectMany(t => Enumerable.Range(0, 40).Select(_ => { double u = random.NextDouble(), v = random.NextDouble(); return t[0] + (t[1] - t[0]) * Math.Min(u, v) + (t[2] - t[0]) * (1 - Math.Max(u, v)); }))];
            bool IsUnclear(Vector3[] places, int body) => bodies.Where((_, i) => i != body).Any(b => places.Count(p => b.Within(p, -1e-6)) > .7 * places.Length && !places.All(p => b.Within(p, b.Wall - 1e-6)));
            if (bodies.SelectMany(b => Sides(b.Faces).Concat(Sides(b.Hollow))).GroupBy(p => p).Any(p => p.Count() > 1) || !mesh && bodies.Select(b => Places(b.Faces)).Where(IsUnclear).Any()) continue;

            var view = random.Next(3) == 0 ? All : All with { X0 = Side() - 20, Y0 = Side() - 20, X1 = Side() + 40, Y1 = Side() + 40 }; if (!(view.X1 > view.X0 + 1 && view.Y1 > view.Y0 + 1)) continue;
            var placed = mesh ? Placed([.. bodies.SelectMany(b => Facets(b.Faces, false).Concat(Facets(b.Hollow, true)))]) : Placed(Solid([.. bodies.SelectMany(b => b.Faces.Concat(b.Hollow))]));
            var regions = Cut(placed, Level(20), view).InView?.Regions ?? [];
            for (var k = 0; k < 300; k++)
            {
                double From(double a, double b) { (a, b) = (Math.Max(a, -60), Math.Min(b, 160)); return a + (b - a) * random.NextDouble(); } var p = new Vector3(From(view.X0, view.X1), From(view.Y0, view.Y1), 20); bool Has(double dx, double dy) => bodies.Any(b => p + new Vector3(dx, dy, 0) is var q && b.Within(q, 0) && !b.Within(q, b.Wall));
                if (!(p.X > view.X0 + .3 && p.X < view.X1 - .3 && p.Y > view.Y0 + .3 && p.Y < view.Y1 - .3) || Has(.3, .3) is var has && (Has(-.3, .3) != has || Has(.3, -.3) != has || Has(-.3, -.3) != has)) continue;
                Assert.True(has == regions.Any(r => r.Loops.Aggregate(false, (inside, l) => inside ^ Inside(l, p.X, p.Y))), $"run {run}: {p} is {(has ? "not " : "")}filled"); checkedPlaces++; if (has) filled++;
            }
        }
        Assert.True(checkedPlaces > 5000 && filled > 400, $"{checkedPlaces} places, {filled} filled");

        static bool Inside(CutLoop l, double x, double y)
        {
            var inside = false; var p = l.Points;
            for (int i = p.Length - 2, j = 0; j < p.Length; i = j, j += 2) if (p[i + 1] > y != p[j + 1] > y && x < p[i] + (y - p[i + 1]) / (p[j + 1] - p[i + 1]) * (p[j] - p[i])) inside = !inside;
            return inside;
        }
    }

    /// <summary>A square tube from one height to another, its sides and its opening so far from the sides of a square of 100.</summary>
    private static Vector3[][][] Tube(double beside, double opening, double low, double high)
    {
        Vector3[] Ring(double at, double z) => [new(at, at, z), new(100 - at, at, z), new(100 - at, 100 - at, z), new(at, 100 - at, z)]; var around = new[] { Ring(beside, low), Ring(opening, low), Ring(beside, high), Ring(opening, high) };
        return [[around[0], around[1]], [around[2], around[3]], .. Enumerable.Range(0, 8).Select(i => { var (a, b, k, n) = (around[i / 4], around[i / 4 + 2], i % 4, (i + 1) % 4); return new[] { new[] { a[k], a[n], b[n], b[k] } }; })];
    }

    /// <summary>The faces of a box or a tube as triangles that look away from it, or into it. Each has corners of its own.</summary>
    private static IEnumerable<Vector3> Facets(Vector3[][][] faces, bool turned)
    {
        var sides = faces.SelectMany(f => f.Length == 1 ? f : Enumerable.Range(0, 4).Select(k => new[] { f[0][k], f[0][(k + 1) % 4], f[1][(k + 1) % 4], f[1][k] }));
        var all = sides.SelectMany(q => new (Vector3 A, Vector3 B, Vector3 C)[] { (q[0], q[1], q[2]), (q[0], q[2], q[3]) }).ToArray();
        foreach (var (a, b, c) in all)
        {
            // From a place just in front of a triangle that looks away one meets the others an even number of times.
            var n = (b - a).Cross(c - a).Unit(); var from = a * .5 + b * .3 + c * .2 + n * 1e-3; var inside = false;
            foreach (var t in all)
            {
                Vector3 u = t.B - t.A, v = t.C - t.A, w = from - t.A, m = u.Cross(v); var size = m.Dot(n); if (Math.Abs(size) < 1e-9) continue;
                var far = -m.Dot(w) / size; w += n * far; double x = w.Cross(v).Dot(m) / m.Dot(m), y = u.Cross(w).Dot(m) / m.Dot(m); if (far > 0 && x > 0 && y > 0 && x + y < 1) inside = !inside;
            }
            yield return a; yield return inside ^ turned ? c : b; yield return inside ^ turned ? b : c;
        }
    }

    /// <summary>A round hollow that touches the crop stays whole, where it is cut and at the far end.</summary>
    [Theory, InlineData(0), InlineData(1e-9), InlineData(-1e-9), InlineData(-.03)]
    public void ARoundHollowMayTouchTheCrop(double beside)
    {
        var ring = Exact["torus"]; var length = 2 * Math.PI * 176 + 2 * 224 * (Math.PI - Math.Acos((176 - beside) / 224)); // at 18 above its middle, where its inner side is 176 from it
        foreach (var turn in new[] { 0, 1, 2, 3 })
        {
            double Border(int side) => side == turn ? 176 - beside : 400; var crop = All with { X0 = -Border(0), Y0 = -Border(1), X1 = Border(2), Y1 = Border(3) };
            double Long(double[] p, int size) => Enumerable.Range(1, p.Length / size - 1).Sum(i => { double x = p[size * i] - p[size * (i - 1)], y = p[size * i + 1] - p[size * (i - 1) + 1]; return Math.Sqrt(x * x + y * y); });
            var region = Cut(ring.Body, Level(18), crop, ring).InView!.Regions;
            Assert.Equal(length, region.SelectMany(r => r.Loops).Sum(l => l.Runs.Where(r => l.Faces[r.From] >= 0).Sum(r => Long([.. Enumerable.Range(r.From, r.To - r.From + 1).SelectMany(i => new[] { l.Points[2 * i % l.Points.Length], l.Points[(2 * i + 1) % l.Points.Length] })], 2))), .5);
            Assert.Equal(length, Cut(ring.Body, Level(40), crop with { Far = -22, FarLines = true }, ring).InView!.Strokes.Where(s => s.Role == StrokeRole.End).Sum(s => Long(s.Points, 3)), .5);
        }
    }

    /// <summary>A line without material, also when all of the sheet lies within the view.</summary>
    [Fact]
    public void ASheetGivesOneLine()
    {
        Vector3[][] Wall(double x, double y, double x1, double y1) => [[new(x, y, 0), new(x1, y1, 0), new(x1, y1, 30), new(x, y, 30)]];
        foreach (var view in new[] { All, All with { Far = -20, X0 = -10, Y0 = -10, X1 = 60, Y1 = 50 } })
            foreach (var walls in new[] { 1, 3 })
            {
                var seen = Cut(Solid([.. new[] { Wall(0, 0, 50, 0), Wall(50, 0, 50, 40), Wall(50, 40, 20, 40) }.Take(walls)]), Level(10), view).InView!; var region = Assert.Single(seen.Regions);
                var line = Assert.Single(region.Loops); Assert.False(line.Closed); Assert.Equal(0, region.Area); Assert.Equal(walls, line.Faces.Distinct().Count()); Assert.DoesNotContain(seen.Triangles, t => t.Face == seen.Shape.Faces.Length);
                (double, double)[] corners = [(0, 0), (50, 0), (50, 40), (20, 40)]; Assert.Equal(corners[..(walls + 1)].Order(), line.Points.Chunk(2).Select(p => (Math.Round(p[0], 6), Math.Round(p[1], 6))).Order());
            }
        var tube = Exact["cylinder"]; var round = Assert.Single(Cut(tube.Body with { Faces = tube.Body.Faces[..1] }, Level(10), All, tube).InView!.Regions); Assert.Equal(0, round.Area); Assert.True(Assert.Single(round.Loops).Closed);
    }

    /// <summary>The edge of a strip may lie beyond the strip, whose triangles then turn over. They say nothing about which way is out.</summary>
    [Fact]
    public void AStripThatFoldsOverDoesNotTurnItsBody()
    {
        var body = Solid(Along((0, 0), (100, 0), (100, 39.97), (100, 40), (0, 40))); double[] rim = [100, 0, 40, 1, 100, 15, 39.94, 1, 100, 30, 40, 1];
        var loose = body with { Edges = [.. body.Edges.Select(e => Runs(e.Curve, new(100, 0, 40), new(100, 30, 40)) ? new EdgeData(new(3, 1, [0, .5, 1], rim), .06) : e)] }; Assert.Single(loose.Edges, e => e.Curve.Count == 3);
        foreach (var place in Placed(loose)) { Assert.True(place.Shape.Closed); Assert.Equal([true], place.Shape.Solid); }
        Assert.Equal(3000, Assert.Single(Cut(loose, Level(20)).InView!.Regions).Area, 6);
    }

    /// <summary>An edge may lie a little beside a flat face, whose triangles follow it. The line stays straight.</summary>
    [Fact]
    public void AnEdgeBesideAFlatFaceDoesNotBendTheLine()
    {
        var box = Solid(Box(0, 0, 0, 100, 60, 40)); double[] top = [0, 0, 40, 1, 50, -.05, 40, 1, 100, 0, 40, 1];
        var loose = box with { Edges = [.. box.Edges.Select(e => Runs(e.Curve, new(0, 0, 40), new(100, 0, 40)) ? new EdgeData(new(3, 1, [0, .5, 1], top), .05) : e)] }; Assert.Single(loose.Edges, e => e.Curve.Count == 3);
        var region = Assert.Single(Cut(loose, Level(20)).InView!.Regions); Assert.Equal(6000, region.Area, 6); Assert.Equal(4, region.Loops[0].Faces.Length);
    }

    /// <summary>The corners of a flat face may lie a little beside it. Where the plane hardly leans from the face, the cut wanders with them. It stays
    /// on the face, also when that bends round an opening.</summary>
    [Fact]
    public void ALineStaysOnAFaceThatHardlyLeans()
    {
        // The inner corners of the front are a little further out than the outer ones, and one is more than the tolerance above the plane.
        (double X, double Z)[] outline = [(0, 0), (100, 0), (100, 100), (90, 100), (90, 10), (10, 10), (10, 100), (0, 100)]; double[] beside = [-.05, -.05, -.05, .05, .05, .05, .12, -.05];
        Vector3 Loose(Vector3 p) => p.Y > 0 ? new(p.X, 30 + beside[Array.IndexOf(outline, (p.X, p.Z))], p.Z) : p; var body = Solid([.. Along(outline).Select(f => f.Select(l => l.Select(Loose).ToArray()).ToArray())]);
        var loose = body with { Edges = [.. body.Edges.Select(e => new EdgeData(e.Curve, .2))] }; var plane = Across(Vector3.UnitY, new(0, 30, 0));
        Assert.InRange(Assert.Single(Cut(loose, plane).InView!.Regions).Area, 200, 2800);
    }

    /// <summary>Triangles without any width are left out. In a solid that opens no line, and what is straight stays straight.</summary>
    [Fact]
    public void AMissingTriangleDoesNotOpenTheLine()
    {
        var body = Solid(Box(0, 0, 0, 100, 60, 40)); var mesh = BodyMesher.Mesh([body], Mesh, new())[0];
        for (var f = 0; f < 6; f++)
            for (var t = 0; t < 2; t++)
            {
                var torn = mesh with { Faces = [.. mesh.Faces.Select((m, i) => i == f ? m with { Triangles = m.Triangles[(3 * t)..(3 * t + 3)] } : m)] }; var shape = ObjectShape.Of(body, torn, .0175); Assert.Equal([true], shape.Solid);
                foreach (var plane in new[] { Level(20), Across(new(1, 0, 0), new(50, 0, 0)), Across(new(1, 1, 1), new(50, 30, 20)) })
                {
                    var region = Assert.Single(KeptDrawing.Draw([new(shape, Affine.Identity)], All with { Turn = Towards(plane) }, null, 1).Objects[0].InView!.Regions);
                    Assert.Equal(Assert.Single(Cut(body, plane).InView!.Regions).Area, region.Area, 6); Assert.True(Assert.Single(region.Loops).Closed);
                }
            }
    }

    // ---- round faces ----

    public static TheoryData<string, double, double, double, double, double, int, int> RoundCuts() => new()
    {
        // shape, normal, distance, area, regions, holes
        { "cylinder", 0, 0, 1, 100, Math.PI * 2500, 1, 0 },
        { "cylinder", 1, 0, 0, 0, 20000, 1, 0 },                       // along the axis
        { "cylinder", 0, 1, 0, 0, 20000, 1, 0 },                       // and through the seam
        { "cylinder", 1, 0, 0, 49.5, 2 * Math.Sqrt(2500 - 49.5 * 49.5) * 200, 1, 0 },
        { "cylinder", 1, 0, 0, 50, 0, 0, 0 },                          // along its side
        { "cylinder", 1, 0, 1, 100 / Math.Sqrt(2), Math.PI * 2500 * Math.Sqrt(2), 1, 0 },
        { "sphere", 0, 0, 1, 0, Math.PI * 6400, 1, 0 },
        { "sphere", 0, 1, 0, 0, Math.PI * 6400, 1, 0 },                // through the seam and both poles
        { "sphere", 1, 0, 0, 0, Math.PI * 6400, 1, 0 },                // through knots and both poles
        { "sphere", 1, 0, 0, .003, Math.PI * 6400, 1, 0 },             // just beside them
        { "sphere", 1, 2, 3, 79.5, Math.PI * (6400 - 79.5 * 79.5), 1, 0 },
        { "sphere", 0, 0, 1, 80, 0, 0, 0 },
        { "torus", 0, 1, 0, 0, 2 * Math.PI * 900, 2, 0 },              // across the ring
        { "torus", 0, 0, 1, 0, Math.PI * (230 * 230 - 170 * 170), 1, 1 }, // along the ring
        { "torus", 0, 0, 1, 29.5, Math.PI * 800 * Math.Sqrt(900 - 29.5 * 29.5), 1, 1 },
        { "torus", 1, 0, 0, 160, Spiric(160), 2, 0 },                  // on both sides of the place where two regions become one
        { "torus", 1, 0, 0, 180, Spiric(180), 1, 0 },
        { "torus", 1, 0, 0, 170, Spiric(170), 0, 0 },
        { "plate", 0, 0, 1, 6, 1e6 - 100 * Math.PI * 400, 1, 100 },
        { "plate", 0, 1, 0, 450, 600 * 12, 11, 0 },                    // through a row of holes
        { "plate", 0, 1, 0, 470, 12000, 1, 0 },                        // along their sides
        { "plate", 1, -1, 0, 0, (1000 * Math.Sqrt(2) - 400) * 12, 11, 0 }, // from corner to corner
    };

    /// <param name="regions">0 where more than one number is right.</param>
    [Theory, MemberData(nameof(RoundCuts))]
    public void RoundFaces(string name, double x, double y, double z, double distance, double area, int regions, int holes)
    {
        var shape = Exact[name]; var normal = new Vector3(x, y, z).Unit();
        foreach (var off in new[] { 0, 1e-9, -1e-9 })
        {
            var cut = Cut(shape.Body, Across(normal, normal * (distance + off)), All, shape).InView?.Regions ?? [];
            if (regions > 0) { Assert.Equal(regions, cut.Length); Assert.Equal(holes, cut.Sum(r => r.Loops.Length - 1)); }
            Assert.InRange(cut.Sum(r => r.Area), area - Around(cut) * Round - 1e-6, area + Around(cut) * Round + 1e-6);
        }
    }

    [Fact]
    public void PlanesAnywhere()
    {
        var random = new Random(3); var hollow = Solid([.. Box(-50, -50, -50, 50, 50, 50), .. Box(-10, -10, -10, 10, 10, 10)]);
        for (var k = 0; k < 8; k++)
        {
            Vector3 Any(double size) => new(size * (random.NextDouble() - .5), size * (random.NextDouble() - .5), size * (random.NextDouble() - .5)); var plane = Across(Any(1), Any(120));
            foreach (var view in new[] { All, All with { Far = -50, X0 = -60, Y0 = -50, X1 = 70, Y1 = 40, FarLines = true } })
            { Cut(hollow, plane, view); foreach (var shape in Exact.Values) Cut(shape.Body, plane, view, shape); }
        }
    }

    /// <summary>A corner of our triangles that happens to be just above the plane is no reason to move the line there.</summary>
    [Fact]
    public void ACoarseToleranceDoesNotMoveRoundLines()
    {
        var coarse = All with { Tolerance = .5 }; var ball = Exact["sphere"];
        for (var z = 60.05; z < 79; z += 2.27)
        { var cut = Assert.Single(Cut(ball.Body, Level(z), coarse, ball).InView!.Regions); Assert.Equal(Math.PI * (6400 - z * z), cut.Area, Around([cut]) * Round); }

        // Nor is a triangle of a mesh that is small enough to lie within the tolerance.
        var small = Sphere(20); var mesh = BodyMesher.Mesh([small.Body], .01, new())[0].Faces[0]; var placed = Placed(mesh.Points, mesh.Triangles);
        for (var z = 15.05; z < 19.4; z += .57)
            foreach (var p in Assert.Single(Cut(placed, Level(z), coarse).InView!.Regions).Loops[0].Points.Chunk(2)) Assert.InRange(small.Distance(new(p[0], p[1], z)), 0, .011);
    }

    /// <summary>Edges may lie a little beside a round face. A plane that leans little from it would make much of that.</summary>
    [Fact]
    public void EdgesBesideAFaceDoNotMoveTheLineInside()
    {
        var body = Exact["cylinder"].Body; EdgeData Wider(EdgeData e) => new(e.Curve with { Points = [.. e.Curve.Points.Select((p, i) => i % 4 < 2 ? p * 50.04 / 50 : p)] }, .05);
        var loose = body with { Edges = [Wider(body.Edges[0]), body.Edges[1], Wider(body.Edges[2])] };
        foreach (var angle in new[] { .03, .05, .08 })
        {
            var plane = Across(new(Math.Cos(angle), 0, Math.Sin(angle)), new(35, 0, 100)); var inside = 0;
            foreach (var p in Assert.Single(Cut(loose, plane, beside: .05).InView!.Regions).Loops[0].Points.Chunk(2).Select(p => plane.At(p[0], p[1])).Where(p => Math.Abs(p.Z - 100) < 40))
            { Assert.Equal(50, Math.Sqrt(p.X * p.X + p.Y * p.Y), 5); inside++; }
            Assert.True(inside > 4);
        }
    }

    /// <summary>A plane that leaves the side of a cylinder just beyond its end, on a surface that is longer than the face.</summary>
    [Fact]
    public void ALineEndsWithItsFace()
    {
        var body = Exact["cylinder"].Body; var (side, half) = (body.Faces[0], body.Faces[0].Loops[0].Select(t => t with { Curve = t.Curve with { Points = [.. t.Curve.Points.Select((v, i) => i % 3 == 1 ? v / 2 : v)] } }).ToArray());
        var longer = body with { Faces = [side with { Surface = side.Surface with { Points = [.. side.Surface.Points.Select((v, i) => i % 4 == 2 ? 2 * v : v)] }, Loops = [half] }, .. body.Faces[1..]] };
        for (var angle = .01; angle < .13; angle += .01)
        {
            Vector3 towards = new(Math.Cos(angle), Math.Sin(angle), 0); var plane = Across(towards - Vector3.UnitZ * .02, towards * 50 + Vector3.UnitZ * 201);
            foreach (var p in Cut(longer, plane).InView!.Regions.SelectMany(r => r.Loops).SelectMany(l => l.Points.Chunk(2))) Assert.InRange(plane.At(p[0], p[1]).Z, -1e-6, 200 + 1e-6);
        }
    }

    /// <summary>At such a plane the whole edge of a hole can lie within the tolerance. One side of it is above the plane all the same.</summary>
    [Fact]
    public void APlateThatHardlyLeansEndsWhereItLeavesThePlane()
    {
        var region = Assert.Single(Cut(Exact["plate"].Body, Across(new(.001, 0, 1), new(545, 500, 0))).InView!.Regions);
        var holes = 50 * Math.PI * 400 + 10 * (400 * Math.Acos(5 / 20d) - 5 * Math.Sqrt(400 - 25));
        Assert.Equal(545 * 1000 - holes, region.Area, Around([region]) * Round); Assert.Equal(51, region.Loops.Length);
    }

    // ---- far end, meshes, lines below a cut ----

    [Fact]
    public void BehindTheFarEndNothingStays()
    {
        var tube = Exact["cylinder"]; var seen = Cut(tube.Body, Level(150), All with { Far = -100, FarLines = true }, tube).InView!; Assert.Equal(Math.PI * 2500, Assert.Single(seen.Regions).Area, 2 * Math.PI * 50 * Round);
        var end = Assert.Single(seen.Strokes, s => s.Role == StrokeRole.End).Points; Assert.Equal(end[0], end[^3], 9); Assert.Equal(end[1], end[^2], 9); Assert.All(end.Chunk(3), p => { Assert.Equal(50, Math.Sqrt(p[0] * p[0] + p[1] * p[1]), 6); Assert.Equal(-100, p[2], 9); });

        // A floor that lies in the far end is seen. One just behind it is not.
        var box = Solid(Box(0, 0, 0, 100, 60, 40)); Assert.Equal(320, KeptDrawingTests.Drawn(Cut(box, Level(80), All with { Far = -40 }), true), 6);
        Assert.Null(Cut(box, Level(80), All with { Far = -39 }).InView);
    }

    /// <summary>One mesh with a closed cube and one that lacks a side.</summary>
    [Fact]
    public void MeshesAreCutByTheSameRules()
    {
        double[] Corners(double x) => [.. Enumerable.Range(0, 8).SelectMany(i => new[] { x + 10 * (i & 1), 10 * (i >> 1 & 1), 10 * (i >> 2) })];
        int[] cube = [0, 1, 3, 0, 3, 2, 4, 5, 7, 4, 7, 6, 0, 1, 5, 0, 5, 4, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 3, 7, 1, 7, 5];
        // A third triangle at an edge opens the part with that edge and no other one, whichever of the three comes first.
        int[][] finned = [.. cube.Select(i => i + 8).Chunk(3), [8, 9, 16]];
        foreach (var turn in new[] { 0, 1, 12 })
        {
            var seen = Cut(Placed([.. Corners(0), .. Corners(30), 35, -5, 20], [.. finned[turn..].Concat(finned[..turn]).SelectMany(t => t), .. cube]), Level(5), All).InView!; Assert.Single(seen.Shape.Solid, s => s);
            var solid = Assert.Single(seen.Regions, r => r.Area > 0); Assert.Equal(100, solid.Area, 6); Assert.All(solid.Loops[0].Points, v => Assert.InRange(v, -1e-9, 10 + 1e-9));
        }
        var both = Placed([.. Corners(0), .. Corners(30)], [.. cube, .. cube.Take(30).Select(i => i + 8)]); KeptDrawing.Item At(double height) => Cut(both, Level(height), All);
        foreach (var height in new[] { 5, 7.3 })
        {
            var regions = At(height).InView!.Regions; Assert.Equal(2, regions.Length);
            Assert.Equal(100, Assert.Single(regions, r => r.Area > 0).Area, 6); Assert.False(Assert.Single(regions, r => r.Area == 0).Loops[0].Closed);
        }
        foreach (var height in new[] { 0, 10 }) { var seen = At(height).InView!; Assert.Empty(seen.Regions); Assert.Equal(200, seen.Triangles.Where(t => t.A.Z > -1).Sum(Area), 6); }
    }

    [Fact]
    public void OnlyWhatRunsAlongACutLineIsLeftOut()
    {
        string Drawn(params double[] line)
        {
            var knots = Enumerable.Range(0, line.Length / 2).Select(i => (double)i).ToArray(); BodyData wire = new([Edge(new(3, 1, knots, [.. line.Chunk(2).SelectMany(p => new[] { p[0], p[1], 5, 1 })]))], []);
            var drawing = KeptDrawing.Draw([Placed(Solid(Box(0, 0, 0, 100, 60, 40)))[0], Placed(wire)[0]], All with { Cut = 20 }, null, 1);
            return string.Join(" ", drawing.Objects[1].Drawn.Single().Where(d => d.To - d.From > 1e-4).Select(d => FormattableString.Invariant($"{(d.Visible ? "seen" : "hidden")} {d.From:0.#####}-{d.To:0.#####}")));
        }
        Assert.Equal("", Drawn(20, 0, 70, 0)); Assert.Equal("", Drawn(0, 0, 100, 0, 100, 60)); Assert.Equal("", Drawn(20, .05, 70, .05));
        Assert.Equal("seen 0-0.25 seen 0.75-1", Drawn(-50, 0, 150, 0)); Assert.Equal("seen 0.5-1", Drawn(100, 30, 100, 90));
        Assert.Equal("seen 0-0.25 hidden 0.25-0.625 seen 0.625-1", Drawn(50, -40, 50, 120));                                   // crosses
        Assert.Equal("seen 0-1", Drawn(50, -40, 50, 0)); Assert.Equal("hidden 0-1", Drawn(50, 40, 50, 0));                    // meet
        Assert.Equal("seen 0-1", Drawn(100, 0, 200, 0)); Assert.Equal("hidden 0.625-1", Drawn(20, 0, 70, 0, 70, 30));          // goes on from the corner, and turns away
        Assert.Equal("seen 0-1", Drawn(20, -1, 70, -1)); Assert.Equal("hidden 0-1", Drawn(20, 1, 70, 1));
    }

    // ---- checks ----

    private static readonly Dictionary<string, Shape> Exact = new() { ["cylinder"] = Cylinder(50, 200), ["sphere"] = Sphere(80), ["torus"] = Torus(200, 30), ["plate"] = Plate() };

    private static Plane3 Level(double z) => Plane3.WorldXY.AtOrigin(new(0, 0, z));
    private static Plane3 Across(Vector3 normal, Vector3 at)
    {
        normal = normal.Unit(); var x = (Math.Abs(normal.X) < .5 ? Vector3.UnitX : Vector3.UnitY).Cross(normal).Unit();
        return new(at, x, normal.Cross(x));
    }
    private static Affine Towards(Plane3 p, double size = 1, bool mirror = false)
    {
        Vector3 x = p.X * (mirror ? -size : size), y = p.Y * size, z = p.Z * size;
        return new(x.X, x.Y, x.Z, -x.Dot(p.Origin), y.X, y.Y, y.Z, -y.Dot(p.Origin), z.X, z.Y, z.Z, -z.Dot(p.Origin));
    }

    private static readonly Affine Block = Towards(Across(new(1, -2, 1.3), new(700, -300, 90)), .4, mirror: true);
    private static Affine Inverse(Affine a)
    {
        var s = Math.Pow(Math.Abs(a.Determinant), -2 / 3d); // it turns and scales evenly
        return new Affine(s * a.Xx, s * a.Yx, s * a.Zx, 0, s * a.Xy, s * a.Yy, s * a.Zy, 0, s * a.Xz, s * a.Yz, s * a.Zz, 0).After(Affine.Identity with { X = -a.X, Y = -a.Y, Z = -a.Z });
    }

    private static readonly ConditionalWeakTable<BodyData, PlacedShape[]> Made = [];
    private static PlacedShape[] Placed(BodyData body) => Made.GetValue(body, _ => [.. new[] { Affine.Identity, Block }.Select(place =>
    {
        var own = Inverse(place).Moved(body); var mesh = BodyMesher.Mesh([own], Mesh / Math.Cbrt(Math.Abs(place.Determinant)), new())[0]; Assert.Null(mesh.Failure); return new PlacedShape(ObjectShape.Of(own, mesh, .0175), place);
    })]);

    private static PlacedShape[] Placed(Vector3[] facets) => Placed([.. facets.SelectMany(p => new[] { p.X, p.Y, p.Z })], [.. Enumerable.Range(0, facets.Length)]);

    private static PlacedShape[] Placed(double[] points, int[] triangles) => [.. new[] { Affine.Identity, Block }.Select(place =>
    {
        var own = Inverse(place).Moved(new([new(new(3, 1, [], [.. points.Chunk(3).SelectMany(p => p.Append(1))]), 0)], [])).Edges[0].Curve.Points;
        return new PlacedShape(ObjectShape.Of([.. own.Where((_, i) => i % 4 < 3)], triangles, .0175), place);
    })];

    /// <param name="beside">How far edges may lie beside their faces. They take the curves along.</param>
    private static KeptDrawing.Item Cut(BodyData body, Plane3 plane, DrawnView? view = null, Shape? exact = null, double beside = Round) => Cut(Placed(body), plane, view ?? All, exact, beside);

    private static KeptDrawing.Item Cut(PlacedShape[] placed, Plane3 plane, DrawnView view, Shape? exact = null, double beside = Round)
    {
        view = view with { Turn = Towards(plane) }; var items = Array.ConvertAll(placed, p => KeptDrawing.Draw([p], view, null, 1).Objects[0]);
        foreach (var item in items) if (item.InView is not null) Check(item, plane, view, exact, beside);
        var (one, block) = (items[0].InView?.Regions ?? [], items[1].InView?.Regions ?? []); Assert.Equal(one.Select(r => (r.Loops.Length, r.Loops[0].Closed)).Order(), block.Select(r => (r.Loops.Length, r.Loops[0].Closed)).Order());
        Assert.Equal(one.Sum(r => r.Area), block.Sum(r => r.Area), 1e-3 + 2 * Around(one) * beside);
        return items[0];
    }

    /// <summary>What every cut must keep to.</summary>
    private static void Check(KeptDrawing.Item item, Plane3 plane, DrawnView view, Shape? exact, double beside)
    {
        var (shape, seen) = (item.Shape, item.InView!); var lid = shape.Faces.Length; var to = view.Turn.After(item.Place); var mirrored = to.Determinant < 0; var tolerance = view.Tolerance;
        var p = shape.Corners.Select(c => { var (x, y, z) = (shape.Points[3 * c], shape.Points[3 * c + 1], shape.Points[3 * c + 2]); return new Vector3(to.Xx * x + to.Xy * y + to.Xz * z + to.X, to.Yx * x + to.Yy * y + to.Yz * z + to.Y, to.Zx * x + to.Zy * y + to.Zz * z + to.Z); }).ToArray();
        var loops = seen.Regions.SelectMany(r => r.Loops).ToArray(); var random = new Random(1);

        // The material is on the left, and the lid lies exactly over it.
        foreach (var region in seen.Regions.Where(r => r.Area > 0))
        {
            Assert.All(region.Loops, l => Assert.True(l.Closed)); Assert.True(Signed(region.Loops[0]) > 0); Assert.All(region.Loops[1..], l => Assert.True(Signed(l) < 0));
        }
        Assert.Equal(seen.Regions.Where(r => r.Area > 0).SelectMany(r => r.Loops).Sum(Signed), seen.Triangles.Where(t => t.Face == lid).Sum(Area), 1e-3);
        CheckCurves(item, view, view.X0 == -Endless ? 1.5 * beside : Tolerance, 2e-4 * Tolerance); // the crop moves corners that are just beyond it
        Assert.All(seen.Triangles.Where(t => t.Face != lid), t => { foreach (var v in new[] { t.A, t.B, t.C }) Assert.InRange(v.Z, view.Far - tolerance - 1e-9, tolerance); });

        // Every line is on the shape, and each side on its face.
        foreach (var loop in loops)
            for (int k = 0, n = loop.Points.Length / 2; k < loop.Faces.Length; k++)
            {
                double x = loop.Points[2 * k], y = loop.Points[2 * k + 1], x1 = loop.Points[2 * ((k + 1) % n)], y1 = loop.Points[2 * ((k + 1) % n) + 1]; var middle = new Vector3((x + x1) / 2, (y + y1) / 2, 0);
                if (loop.Faces[k] < 0) { Assert.True(Least(Math.Abs(middle.X - view.X0), Math.Abs(middle.X - view.X1), Math.Abs(middle.Y - view.Y0), Math.Abs(middle.Y - view.Y1)) < 1e-6); continue; }
                if (exact is not null)
                {
                    var far = exact.Distance(plane.At(middle.X, middle.Y)); Assert.True(far <= (view.X0 == -Endless ? 1.1 * Round : Tolerance), $"a line is {far} beside the shape at {middle}"); // the crop moves corners that are just beyond it
                    if (view.X0 == -Endless) { far = exact.Distance(plane.At(x, y)); Assert.True(far <= 1e-4, $"a corner is {far} beside the shape at {x}, {y}"); }
                }
                if (random.Next(loop.Faces.Length) < 4) { var face = shape.Faces[loop.Faces[k]]; Assert.True(Enumerable.Range(face.First, face.Count).Any(t => IsNear(middle, p[3 * t], p[3 * t + 1], p[3 * t + 2], 1.1 * Mesh)), $"a side is beside its face at {middle}"); }
            }

        // Of each edge what lies below the plane is there, and nothing else. A round one runs on its curve, which is off the sides of the triangles.
        var corners = new Dictionary<int, Vector3>(); for (var i = 0; i < p.Length; i++) corners[shape.Corners[i]] = p[i];
        for (var e = 0; e < shape.Edges.Length && view.X0 == -Endless; e++)
        {
            var edge = shape.Edges[e]; var strokes = seen.Strokes.Where(s => s.Edge == e).Select(s => s.Points.Chunk(3).Select(q => new Vector3(q[0], q[1], q[2])).ToArray()).ToArray(); var off = 1.1 * (edge.Curve is null ? Round : Mesh);
            for (var i = 1; i < edge.Chain.Length; i++)
            {
                if (!corners.TryGetValue(edge.Chain[i - 1], out var a) || !corners.TryGetValue(edge.Chain[i], out var b)) continue;
                var z = (a.Z + b.Z) / 2; if (Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) < 2 * tolerance || Math.Abs(z) < 2 * tolerance || Math.Abs(z - view.Far) < 2 * tolerance) continue;
                Assert.True(strokes.Any(s => Enumerable.Range(1, s.Length - 1).Any(k => IsNear((a + b) * .5, s[k - 1], s[k], s[k], off))) == (z < 0 && z > view.Far), $"edge {e} at {(a + b) * .5}");
            }
        }

        // A line that ends at the plane, and not at a corner of the shape, ends on the cut.
        if (view.X0 == -Endless) foreach (var s in seen.Strokes.Where(s => s.Edge >= 0 || s.Role == StrokeRole.Fold))
            foreach (var end in new[] { new Vector3(s.Points[0], s.Points[1], s.Points[2]), new Vector3(s.Points[^3], s.Points[^2], s.Points[^1]) })
                if (Math.Abs(end.Z) < 1e-5 && (s.Edge < 0 || !shape.Edges[s.Edge].Chain.Any(c => corners.TryGetValue(c, out var at) && (at - end).Length < 2 * tolerance)))
                    Assert.True(loops.Any(l => IsNear(l, end.X, end.Y, s.Edge < 0 ? 1.1 * Round : 1e-3)), $"a line of edge {s.Edge} ends beside the cut at {end}");

        // From above one sees what was there below the plane, or the lid. Close to a line either side will do, or the triangles that end there.
        bool IsFlat(int first, int count) => p.AsSpan(3 * first, 3 * count).ToArray().All(c => Math.Abs(c.Z) <= tolerance);
        var flat = shape.IsMesh ? [.. Enumerable.Range(0, shape.Triangles).Select(t => IsFlat(t, 1))] : shape.Faces.SelectMany(f => Enumerable.Repeat(IsFlat(f.First, f.Count), f.Count)).ToArray(); var lines = loops.SelectMany(l => l.Points.Chunk(2)).ToArray();
        for (var k = 0; k < 12; k++)
        {
            double x, y; if (k % 3 == 0 || lines.Length == 0) { var (c, d, e) = (p[random.Next(p.Length)], p[random.Next(p.Length)], p[random.Next(p.Length)]); x = .12347 * c.X + .34519 * d.X + .53129 * e.X; y = .23417 * c.Y + .43211 * d.Y + .33359 * e.Y; }
            else { var at = lines[random.Next(lines.Length)]; var size = Math.Pow(10, 1 - 6 * random.NextDouble()); x = at[0] + size * (random.NextDouble() - .5); y = at[1] + size * (random.NextDouble() - .5); }
            if (x < view.X0 + 1 || x > view.X1 - 1 || y < view.Y0 + 1 || y > view.Y1 - 1) continue;
            var now = -Endless; foreach (var t in seen.Triangles) if (Height(new(t.A.X, t.A.Y, t.A.Z), new(t.B.X, t.B.Y, t.B.Z), new(t.C.X, t.C.Y, t.C.Z), x, y, out _) is { } z) now = Math.Max(now, t.Face == lid ? 0 : z);
            double low = Endless, high = -Endless; const double near = 3 * Mesh; foreach (var (dx, dy) in new[] { (0d, 0d), (near, 0), (-near, 0), (0, near), (0, -near) }) { var z = Before(x + dx, y + dy); low = Math.Min(low, z); high = Math.Max(high, z); }
            Assert.True(now >= low - 5 * Mesh && (now <= high + 5 * Mesh || now <= 0 && loops.Any(l => IsNear(l, x, y, 2 * Mesh))), $"at {x}, {y} one sees {now}, and not {low} to {high}");
        }
        double Before(double x, double y)
        {
            var top = -Endless; var inside = 0;
            for (var t = 0; t < shape.Triangles; t++)
            {
                if (Height(p[3 * t], p[3 * t + 1], p[3 * t + 2], x, y, out var up) is not { } z || z < view.Far - tolerance) continue;
                if (z <= (flat[t] ? tolerance : 0)) top = Math.Max(top, z); else if (shape.Solid[shape.PartOf[shape.FaceOf[t]]]) inside += up != mirrored ? 1 : -1;
            }
            return inside > 0 ? 0 : top;
        }
    }

    /// <summary>The true curves of round faces. They start and end where the sides do, and stay in the plane and close to the sides. The area is what they
    /// enclose.</summary>
    /// <param name="near">How far they and the sides may be apart.</param>
    /// <param name="off">How far they may be from the plane. What is hardly above it counts as in it.</param>
    internal static void CheckCurves(KeptDrawing.Item item, DrawnView view, double near, double off)
    {
        var to = view.Turn.After(item.Place); Vector3 InView(Vector3 p) => new(to.Xx * p.X + to.Xy * p.Y + to.Xz * p.Z + to.X, to.Yx * p.X + to.Yy * p.Y + to.Yz * p.Z + to.Y, to.Zx * p.X + to.Zy * p.Y + to.Zz * p.Z + to.Z - view.Cut);
        foreach (var region in item.InView!.Regions)
        {
            double fine = 0, coarse = 0;
            foreach (var loop in region.Loops)
            {
                var at = 0; var start = new Vector3(loop.Points[0], loop.Points[1], 0); var ends = new List<(Vector3 From, Vector3 To)>(); bool IsCropped(Vector3 p) => Least(Math.Abs(p.X - view.X0), Math.Abs(p.X - view.X1), Math.Abs(p.Y - view.Y0), Math.Abs(p.Y - view.Y1)) < 1e-6;
                foreach (var (from, end, curves) in loop.Runs)
                {
                    var face = loop.Faces[from]; Assert.Equal(at, from); at = end; Assert.All(loop.Faces[from..end], f => Assert.Equal(face, f)); if (face >= 0) Assert.Equal(item.Shape.Faces[face] is { Round: true, Data: not null }, curves.Length > 0);
                    Vector3[] sides = [.. Enumerable.Range(from, end - from + 1).Select(i => 2 * i % loop.Points.Length).Select(i => new Vector3(loop.Points[i], loop.Points[i + 1], 0))];
                    if (curves.Length == 0) { Add(sides, 1); ends.Add((sides[0], sides[^1])); continue; }
                    var places = Array.ConvertAll(curves, c => Array.ConvertAll(Places(c, c.Knots[0], c.Knots[^1]), InView)); foreach (var part in places) Add(part, part.Length == 2 ? 1 : 2);
                    for (var i = 1; i < places.Length; i++) Same(places[i - 1][^1], places[i][0]);
                    Assert.All(places.SelectMany(p => p), p => Assert.InRange(Math.Abs(p.Z), 0, off)); var way = new Way([.. places.SelectMany(p => p)]); Assert.All(sides, p => Assert.InRange(way.From(p), 0, near));
                    // It goes through the corners between two faces. Where the crop ends it, it meets the border itself, and not the side of a triangle.
                    ends.Add((places[0][0], places[^1][^1])); if (face < 0 || loop.Closed && end - from == loop.Faces.Length) continue;
                    foreach (var (corner, place) in new[] { (sides[0], ends[^1].From), (sides[^1], ends[^1].To) }) if (IsCropped(corner)) Assert.True(IsCropped(place), $"{place} is not on the border"); else Same(corner, place);
                }
                Assert.Equal(loop.Faces.Length, at); for (var i = loop.Closed ? 0 : 1; i < ends.Count; i++) Same(ends[(i + ends.Count - 1) % ends.Count].To, ends[i].From);

                // Twice what lies between some places and the start, from place to place and by two at a time.
                void Add(Vector3[] p, int step) { fine += Between(p, 1); coarse += Between(p, step); }
                double Between(Vector3[] p, int step) { double sum = 0; for (var i = step; i < p.Length; i += step) sum += (p[i - step] - start).Cross(p[i] - start).Z; return sum; }
            }
            if (region.Area > 0) Assert.Equal((4 * fine - coarse) / 6, region.Area, 3e-7 * region.Area + 1e-6);
        }
        static void Same(Vector3 a, Vector3 b) => Assert.InRange((a - b).Length, 0, 1e-8);
    }

    /// <summary>Of a triangle above a place.</summary>
    /// <param name="up">It is seen anticlockwise.</param>
    private static double? Height(Vector3 a, Vector3 b, Vector3 c, double x, double y, out bool up)
    {
        double u = (a.X - x) * (b.Y - y) - (a.Y - y) * (b.X - x), v = (b.X - x) * (c.Y - y) - (b.Y - y) * (c.X - x), w = (c.X - x) * (a.Y - y) - (c.Y - y) * (a.X - x); up = u + v + w > 0;
        return u > 0 && v > 0 && w > 0 || u < 0 && v < 0 && w < 0 ? (v * a.Z + w * b.Z + u * c.Z) / (u + v + w) : null;
    }

    private static bool IsNear(Vector3 p, Vector3 a, Vector3 b, Vector3 c, double within)
    {
        if (Math.Min(a.X, Math.Min(b.X, c.X)) > p.X + within || Math.Max(a.X, Math.Max(b.X, c.X)) < p.X - within || Math.Min(a.Y, Math.Min(b.Y, c.Y)) > p.Y + within || Math.Max(a.Y, Math.Max(b.Y, c.Y)) < p.Y - within) return false;
        var n = (b - a).Cross(c - a); bool Left(Vector3 from, Vector3 to) => n.Dot((to - from).Cross(p - from)) >= 0;
        bool Along(Vector3 from, Vector3 to) { var side = to - from; var square = side.Dot(side); return (p - from - side * (square > 0 ? Math.Clamp((p - from).Dot(side) / square, 0, 1) : 0)).Length <= within; }
        return Along(a, b) || Along(b, c) || Along(c, a) || n.Length > 0 && Left(a, b) && Left(b, c) && Left(c, a) && Math.Abs(n.Dot(p - a)) <= within * n.Length;
    }
    private static bool IsNear(CutLoop l, double x, double y, double within)
    {
        var p = l.Points; for (var i = 0; i < 2 * l.Faces.Length; i += 2) { var j = (i + 2) % p.Length; Vector3 from = new(p[i], p[i + 1], 0), to = new(p[j], p[j + 1], 0); if (IsNear(new(x, y, 0), from, to, to, within)) return true; }
        return false;
    }
    private static double Least(params double[] values) => values.Min();
    private static double Area(Triangle t) => Math.Abs((t.B.X - t.A.X) * (t.C.Y - t.A.Y) - (t.B.Y - t.A.Y) * (t.C.X - t.A.X)) / 2;
    private static double Signed(CutLoop l) { var p = l.Points; double sum = 0; for (int i = 0, k = p.Length - 2; i < p.Length; k = i, i += 2) sum += (p[k] * p[i + 1] - p[i] * p[k + 1]) / 2; return sum; }
    private static double Around(CutRegion[] regions) => regions.SelectMany(r => r.Loops).Sum(l => l.Faces.Select((_, i) => { var p = l.Points; var j = (2 * i + 2) % p.Length; return Math.Sqrt(Math.Pow(p[j] - p[2 * i], 2) + Math.Pow(p[j + 1] - p[2 * i + 1], 2)); }).Sum());
    private static bool Runs(CurveData c, Vector3 a, Vector3 b)
    { Vector3 from = new(c.Points[0], c.Points[1], c.Points[2]), to = new(c.Points[^4], c.Points[^3], c.Points[^2]); return (from - a).Length + (to - b).Length < 1e-9 || (from - b).Length + (to - a).Length < 1e-9; }

    /// <summary>How much of the plane at a distance from the axis is in the torus.</summary>
    private static double Spiric(double distance)
    {
        double sum = 0; const int n = 200_000; const double wide = 400d / n;
        for (var i = 0; i < n; i++) { var y = (i + .5) * wide - 200; sum += 2 * Math.Sqrt(Math.Max(0, 900 - Math.Pow(Math.Sqrt(distance * distance + y * y) - 200, 2))) * wide; }
        return sum;
    }

    // ---- bodies with flat faces ----

    /// <summary>A body of flat faces, each given by its loops of corners. Sides between the same two corners are one edge.</summary>
    private static BodyData Solid(params Vector3[][][] faces)
    {
        var edges = new List<EdgeData>(); var known = new Dictionary<(Vector3, Vector3), int>();
        FaceData Face(Vector3[][] loops)
        {
            var all = loops.SelectMany(l => l).ToArray(); Vector3 o = all[0], x = (all[1] - o).Unit(), z = all.Select(p => x.Cross(p - o)).MaxBy(n => n.Length).Unit(), y = z.Cross(x);
            double U(Vector3 p) => (p - o).Dot(x); double V(Vector3 p) => (p - o).Dot(y);
            double u0 = all.Min(U), u1 = all.Max(U) - u0, v0 = all.Min(V), v1 = all.Max(V) - v0;
            return new(Flat(o + x * u0 + y * v0, x * u1, y * v1), [.. loops.Select(l => l.Select((a, i) =>
            {
                var b = l[(i + 1) % l.Length]; var reversed = known.TryGetValue((b, a), out var edge);
                if (!reversed && !known.TryGetValue((a, b), out edge)) { known[(a, b)] = edge = edges.Count; edges.Add(Edge(Line(a, b))); }
                return Trim((U(a) - u0) / u1, (V(a) - v0) / v1, (U(b) - u0) / u1, (V(b) - v0) / v1, edge, reversed);
            }).ToArray())]);
        }
        FaceData[] made = [.. faces.Select(Face)];
        return new([.. edges], made);
    }

    private static Vector3[][][] Box(double x, double y, double z, double x1, double y1, double z1)
    {
        Vector3 P(int i) => new((i & 1) == 0 ? x : x1, (i & 2) == 0 ? y : y1, (i & 4) == 0 ? z : z1);
        return [.. new[] { new[] { 0, 1, 3, 2 }, [4, 5, 7, 6], [0, 1, 5, 4], [2, 3, 7, 6], [0, 2, 6, 4], [1, 3, 7, 5] }.Select(f => new[] { f.Select(P).ToArray() })];
    }

    /// <summary>An outline in x and z, 30 deep.</summary>
    private static Vector3[][][] Along(params (double X, double Z)[] outline)
    {
        Vector3 P(int i, double y) => new(outline[i % outline.Length].X, y, outline[i % outline.Length].Z); var n = Enumerable.Range(0, outline.Length).ToArray();
        return [[[.. n.Select(i => P(i, 0))]], [[.. n.Select(i => P(i, 30))]], .. n.Select(i => new[] { new[] { P(i, 0), P(i + 1, 0), P(i + 1, 30), P(i, 30) } })];
    }
}
