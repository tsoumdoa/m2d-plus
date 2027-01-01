using System.Runtime.InteropServices;
using System.Security.Cryptography;
using M2DPlus.Core.Experimental;
using M2DPlus.Core.Experimental.IntervalVisibility;
using Xunit;
using static M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer;

namespace M2DPlus.Core.Tests;

/// <summary>What may and may not hide a line, one case for each fault the independent reviews of 2026-12-22 found in the engine.</summary>
public sealed class IntervalRuleTests
{
    private const double Tolerance = .5;
    private static Triangle Tri(int face, params double[] p) => new(new(p[0], p[1], p[2]), new(p[3], p[4], p[5]), new(p[6], p[7], p[8]), face);
    private static IntervalPiece[] Solve(Triangle[] triangles, params IntervalLine[] lines) => IntervalEngine.Solve(triangles, lines, Tolerance, 1).Pieces;
    private static double Length(IntervalLine line) => Math.Sqrt(Enumerable.Range(0, 3).Sum(i => Math.Pow(line.Points[i + 3] - line.Points[i], 2)));
    private static double Hidden(Triangle[] triangles, params IntervalLine[] lines) => Solve(triangles, lines).Where(p => p.Line == 0 && !p.Visible).Sum(p => p.To - p.From) * Length(lines[0]);

    [Theory] [InlineData(.0002)] [InlineData(.001)] [InlineData(.01)]
    public void AThinTriangleHidesNothingBeyondItsTip(double width)
    {
        var sliver = Tri(0, 0, 0, 10, 1000, 0, 10, 1000, width, 10);
        Assert.Equal(0, Hidden([sliver], new([-500, 0, 0, -1, 0, 0]), new([0, -500, 0, 0, 500, 0])));
        Assert.Equal(500, Hidden([sliver], new IntervalLine([500, width / 4, 0, 1500, width / 4, 0])), 3);
    }

    [Fact] public void ALineOnAGridLineIsNotLost()
    {
        // 12,544 triangles make a seven by seven grid. Lines on every value that rounding can put on either side of a grid line.
        List<Triangle> triangles = [Tri(0, -550, -550, 100, 550, -550, 100, 550, 550, 100), Tri(0, -550, -550, 100, 550, 550, 100, -550, 550, 100)];
        while (triangles.Count < 12544) triangles.Add(Tri(1, 0, 0, -500, 1, 0, -500, 0, 1, -500));
        List<IntervalLine> lines = [];
        for (var i = 0; i < 20000; i++) { var y = -500 + i / 19999d * 1000; lines.Add(new([-400, y, 0, 400, y, 0])); }
        for (var k = 1; k < 7; k++)
        {
            var y = -500 + k * (1000 / 7d); for (var i = 0; i < 3; i++) y = Math.BitDecrement(y);
            for (var i = 0; i < 6; i++, y = Math.BitIncrement(y)) { lines.Add(new([-400, y, 0, 400, y, 0])); lines.Add(new([y, -400, 0, y, 400, 0])); }
        }
        Assert.DoesNotContain(Solve([.. triangles], [.. lines]), p => p.Visible);
        // The same with two lines for the extent only, which puts the grid lines at the sampled lines themselves.
        IntervalLine[] few = [new([-500, -500, 0, 500, -500, 0]), new([-500, 500, 0, 500, 500, 0]), .. lines.Skip(20000)];
        Assert.DoesNotContain(Solve([.. triangles], few), p => p.Visible);
    }

    [Fact] public void ACoverReplacesOnlyWhatItHidesItself()
    {
        // Its own curved face covers the line, too close to count. A foreign face just behind that one still hides the line.
        double[] Tilted(double z) => [-100, -100, z - 2000, 400, -100, z - 2000, -100, 400, z + 8000];
        IntervalLine own = new([0, 0, 0, 100, 0, 0], 0, -1, .1);
        Assert.Equal(100, Hidden([Tri(1, Tilted(1))], own), 3);
        Assert.Equal(100, Hidden([Tri(0, Tilted(1.5)), Tri(1, Tilted(1))], own), 3);

        // A steep cover needs more distance before it counts than the flat face right behind it.
        double[] Plane(double z, double dx, double dy) => [-100, -100, z - 100 * dx - 100 * dy, 5000, -100, z + 5000 * dx - 100 * dy, -100, 5000, z - 100 * dx + 5000 * dy];
        IntervalLine line = new([0, 0, 0, 2000, 0, 0]);
        var flat = Tri(0, Plane(.05, .0003, 0)); var steep = Tri(1, Plane(.35, .0003, 4000));
        Assert.True(Hidden([flat, steep], line) >= Hidden([flat], line) - 1e-6);
        Assert.True(Hidden([flat, steep], line) >= Hidden([steep], line) - 1e-6);
    }

    [Fact] public void AFreeCurveNearASlopeIsMeasuredSquareToIt()
    {
        // The slope rises 5 in 1 across the line, so 2 in front along the view is .39 square to it, and 4 is .78.
        Triangle[] Slope(double gap) => [Tri(0, -10, -50, gap - 250, 110, -50, gap - 250, 110, 50, gap + 250), Tri(0, -10, -50, gap - 250, 110, 50, gap + 250, -10, 50, gap + 250)];
        double[] line = [0, 0, 0, 100, 0, 0];
        Assert.Equal(0, Hidden(Slope(2), new IntervalLine(line, OwnError: .6))); // drawn on it, as far as anyone can tell
        Assert.Equal(100, Hidden(Slope(4), new IntervalLine(line, OwnError: .6)), 3);
        Assert.Equal(100, Hidden(Slope(2), new IntervalLine(line, 1, -1, .6)), 3); // the edge of another face
        Assert.Equal(100, Hidden(Slope(2), new IntervalLine(line)), 3);
    }

    [Fact] public void ASteepOwnFacetHidesWhatLiesDeeperThanTheFacet()
    {
        // A facet as near an outline: half a millimetre wide and 25 deep, so 0.1 mm sideways is 5 mm in depth.
        Triangle[] facet = [Tri(0, 9.5, 0, 2, 10, 0, 27, 9.5, 100, 2), Tri(0, 10, 0, 27, 10, 100, 27, 9.5, 100, 2)];
        IntervalLine At(double z, double error = .1) => new([9.55, 10, z, 9.55, 89, z], 0, -1, error);
        Assert.Equal(79, Hidden(facet, At(0)), 3);    // 4.5 behind it, and 2 below its lowest corner
        Assert.Equal(0, Hidden(facet, At(3)), 3);     // beside the facet, 0.03 from it
        Assert.Equal(79, Hidden(facet, At(3, .01)), 3);
        // Beside the inner diagonal too. A facet does not know its neighbours, so it must not count as ending there.
        Assert.Equal(0, Hidden(facet, new IntervalLine([9.55, 10, 3, 9.55, 100, 3], 0, -1, .1)), 3);
        // A line that dives past the facet's lowest corner is hidden from there.
        Assert.Equal(48, Hidden(facet, new IntervalLine([9.55, 10, 3.9, 9.55, 90, -1.1], 0, -1, .1)) * 80 / Math.Sqrt(80 * 80 + 25), 0);
    }

    [Fact] public void ItsOwnFaceHidesAnOutlineOnlyFromInFrontOfBothSides()
    {
        // The face turns away at 9.6. Just above, one of its facets reaches 0.05 past the line and ends 2 above it.
        Triangle[] Sheet(double x0, double z0, double x1, double z1, int face = 0) => [Tri(face, x0, 0, z0, x1, 0, z1, x0, 100, z0), Tri(face, x1, 0, z1, x1, 100, z1, x0, 100, z0)];
        IntervalLine line = new([9.6, 10, 0, 9.6, 90, 0], 0, -1, .2, true); Triangle[] near = Sheet(9.55, 2, 10.5, 30);
        Assert.Equal(80, Hidden(near, line with { Outline = false }), 3);
        Assert.Equal(0, Hidden(near, line), 3);
        // Another part of the face, over both sides: hidden. Up to the line only, such as the next turn of a spring: the line between them shows.
        Assert.Equal(80, Hidden([.. near, .. Sheet(0, 50, 20, 50)], line), 3); Assert.Equal(80, Hidden([.. near, .. Sheet(0, 50, 9.56, 50)], line), 3);
        Assert.Equal(0, Hidden([.. Sheet(9.61, 2, 10.5, 30), .. Sheet(0, 5, 9.59, 5)], line), 3);
        // Where it ends nearer to the line than their errors, the line shows beside that end.
        Assert.Equal(0, Hidden([.. near, .. Sheet(0, 50, 9.35, 50)], line), 3); Assert.Equal(0, Hidden(Sheet(9.55, 50, 20, 50), line), 3); Assert.Equal(80, Hidden(Sheet(9.55, 50, 20, 50, 1), line), 3);
        // A sheet 1 m high and 2 mm out of plumb, folded back at its foot. An outline behind it, 30 below its foot, is hidden however tall the sheet is.
        Triangle[] tall = [.. Sheet(0, 0, 2, 1000), .. Sheet(-5, -15, 0, 0)];
        foreach (var turned in new double[][] { [.12, 90, -30, .12, 10, -30], [.12, 10, -30, .12, 90, -30] }) Assert.Equal(80, Hidden(tall, new IntervalLine(turned, 0, -1, .21, true)), 3);
        // So is one that lies on a slope, where each facet of the tall sheet reaches from far below the line to far above it.
        static Triangle Up(Triangle t) { static Vertex Rise(Vertex v) => v with { Z = v.Z + v.Y }; return t with { A = Rise(t.A), B = Rise(t.B), C = Rise(t.C) }; }
        Assert.Equal(80, Hidden([.. tall.Select(Up)], new IntervalLine([.12, 10, -20, .12, 90, 60], 0, -1, .21, true)) / Math.Sqrt(2), 3);
        // A cover that hides what one side needs must not take it away: face 1 is in front of that part of the face everywhere, but not enough in front of the line.
        Triangle[] both = [.. Sheet(0, 50, 9.9, 50), .. Sheet(10, .2, 30, 24.2)]; IntervalLine edge = new([9.5, 10, 0, 9.5, 90, 0], 0, -1, 1, true);
        Assert.Equal(80, Hidden(both, edge), 3); Assert.Equal(80, Hidden([.. both, Tri(1, -90, -300, -119.1, 310, -300, 360.9, -90, 400, -119.1)], edge), 3);
        // Half the line has the other part above it.
        Assert.Equal(40, Hidden([.. near, Tri(0, 0, 50, 50, 20, 50, 50, 0, 150, 50), Tri(0, 20, 50, 50, 20, 150, 50, 0, 150, 50)], line), 3);
    }

    [Fact] public void AWallThatHardlyLeansHidesWhatIsBelowIt()
    {
        // 3 m high and 0.6 mm out of plumb, so a line half a metre below it is still within 0.25 mm of its plane.
        Triangle[] wall = [Tri(0, 0, 0, 0, .6, 0, 3000, .6, 2000, 3000), Tri(0, 0, 0, 0, .6, 2000, 3000, 0, 2000, 0)];
        Assert.Equal(1800, Hidden(wall, new IntervalLine([.12, 100, -500, .12, 1900, -500], OwnError: .25)), 3); // a free curve
        Assert.Equal(1800, Hidden(wall, new IntervalLine([.06, 100, -200, .06, 1900, -200], 0, -1, .11)), 3);   // the other edge of a face folded under it
    }

    [Fact] public void ASteepFaceHidesALineWellBehindItInALargeSite()
    {
        Triangle[] wall = [Tri(0, 0, 0, 0, 2, 0, 4000, 0, 1000, 0), Tri(0, 2, 0, 4000, 2, 1000, 4000, 0, 1000, 0)];
        Assert.Equal(800, Hidden(wall, new([.5, 100, 997, .5, 900, 997]), new([0, 0, 0, 1e8, 0, 0])), 3);
    }

    [Fact] public void TheFlushRuleDependsNeitherOnTheMeshNorOnAHairsBreadth()
    {
        Triangle[] whole = [Tri(0, -10, -10, 0, 2500, -10, 0, -10, 2500, 0)];
        static Triangle[] Plate(params double[] cuts) => [.. cuts.Zip(cuts.Skip(1)).SelectMany(c => new[] { Tri(0, c.First, 0, 0, c.Second, 0, 0, c.Second, 100, 0), Tri(0, c.First, 0, 0, c.Second, 100, 0, c.First, 100, 0) })];
        IntervalLine Sinking(double depth) => new([0, 50, -.001, 1000, 50, -depth]);
        // Hidden from where it is the tolerance behind, less what it sinks over four tolerances of its length.
        double Expected(double depth) { double slope = (depth - .001) / Math.Sqrt(1e6 + Math.Pow(depth - .001, 2)); return Math.Max(0, (depth - (Tolerance - 4 * Tolerance * slope)) / slope); }
        foreach (var plate in new[] { whole, Plate(0, 1000), Plate(0, 500, 1000), Plate(0, 833, 1000), Plate(0, 832.9, 833.2, 833.21, 1000) }) Assert.Equal(Expected(.6), Hidden(plate, Sinking(.6)), 3);
        Assert.Equal(0, Hidden(whole, Sinking(.49)));
        Assert.InRange(Hidden(whole, Sinking(.5001)) - Hidden(whole, Sinking(.4999)), .1, 1);
        // An edge that goes behind a face at an ordinary angle disappears where it meets the face.
        Assert.Equal(500 * Math.Sqrt(2), Hidden(whole, new IntervalLine([0, 50, 500, 1000, 50, -500])), 2);
    }

    [Fact] public void ALineFlushOnAPlateKeepsItsLengthBesideWhatCrossesInFront()
    {
        // 0.005 behind a plate and 100 behind twenty posts of 1 mm. Only the posts hide anything.
        List<Triangle> triangles = [Tri(0, 0, 0, .005, 1000, 0, .005, 1000, 100, .005), Tri(0, 0, 0, .005, 1000, 100, .005, 0, 100, .005)];
        for (var k = 0; k < 20; k++) { double x = 25 + 50 * k; triangles.Add(Tri(1 + k, x, 0, 100, x + 1, 0, 100, x + 1, 100, 100)); triangles.Add(Tri(1 + k, x, 0, 100, x + 1, 100, 100, x, 100, 100)); }
        Assert.Equal(20, Hidden([.. triangles], new IntervalLine([0, 50, 0, 1000, 50, 0])), 2);
    }

    [Theory] [InlineData(20, 45)] [InlineData(20, 80)] [InlineData(60, 30)] [InlineData(300, 60)] [InlineData(300, 5)]
    public void RingsOnATiltedPipeAgreeWithTheTrueCylinder(double radius, double tilt)
    {
        // True circles against facets turned by a third of a step. A point is seen when the true surface faces the viewer there. Left out:
        // where the facets, which lie inside the true outline, cannot tell. That is twice the mesh error, measured across the outline.
        const double error = .1, length = 4000; double c = Math.Cos(tilt * Math.PI / 180), s = Math.Sin(tilt * Math.PI / 180);
        double[] At(double angle, double along) { double x = radius * Math.Cos(angle), up = radius * Math.Sin(angle); return [x, c * along - s * up, s * along + c * up]; }
        var sides = (int)Math.Ceiling(Math.PI / Math.Acos(1 - error / radius)); Triangle[] pipe = [.. Enumerable.Range(0, sides).SelectMany(k =>
        {
            double a = 2 * Math.PI * (k + .33) / sides, b = 2 * Math.PI * (k + 1.33) / sides;
            return new[] { Tri(0, [.. At(a, 0), .. At(b, 0), .. At(b, length)]), Tri(0, [.. At(a, 0), .. At(b, length), .. At(a, length)]) };
        })];
        double[] places = [600, 1000, 1400]; // far enough from both open ends that the wall in front is there
        IntervalLine[] rings = [.. places.Select(z => new IntervalLine([.. Enumerable.Range(0, 1441).SelectMany(k => At(2 * Math.PI * (k % 1440) / 1440, z))], 0, -1, error * 1.1))];
        var pieces = Solve(pipe, rings); var unclear = Math.Acos(1 - 2 * error / radius); var wrong = new List<string>();
        for (var ring = 0; ring < rings.Length; ring++) for (var i = 0; i < 7200; i++)
        {
            double f = (i + .5) / 7200, angle = 2 * Math.PI * f, away = Math.Asin(Math.Abs(Math.Sin(angle))); if (away < unclear) continue;
            if (pieces.First(p => p.Line == ring && f <= p.To).Visible != angle < Math.PI) wrong.Add($"ring {ring} at {angle:F3}");
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count}: {string.Join(", ", wrong.Take(5))}");
    }

    [Fact] public void EveryLineNeedsWholeVertices()
    {
        foreach (var points in new double[]?[] { null, [], [1, 2], [0, 0, 0, 1] }) Assert.Throws<ArgumentException>(() => Solve([], new([0, 0, 0, 1, 0, 0]), new(points!)));
    }

    [Fact] public void SolvesAtTheSameTimeDoNotAffectEachOther()
    {
        var scenes = Enumerable.Range(0, 8).Select(i => Tangle(500 + i, 60 + 300 * (i % 2))).ToArray(); var alone = scenes.Select(s => IntervalEngine.Solve(s.Triangles, s.Lines, Tolerance, 1).Pieces).ToArray();
        Parallel.For(0, 64, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => Assert.Equal(alone[i % 8], IntervalEngine.Solve(scenes[i % 8].Triangles, scenes[i % 8].Lines, Tolerance, 1 + i % 4).Pieces));
    }

    [Fact] public void ABudgetNearTheRealSizeIsEnough()
    {
        // Growing lists count the new and the old copy only while both exist, and lists that have been copied into place no longer count.
        var random = new Random(7); double F(double lo, double hi) => lo + random.NextDouble() * (hi - lo);
        Triangle[] triangles = [.. Enumerable.Range(0, 60000).Select(_ => { double x = F(0, 1000), y = F(0, 1000), z = F(0, 50); return Tri(0, x, y, z, x + 6, y, z, x, y + 6, z); })];
        IntervalLine[] lines = [.. Enumerable.Range(0, 20000).Select(_ => { double x = F(0, 1000), y = F(0, 1000), z = F(0, 50); return new IntervalLine([x, y, z, x + F(-9, 9), y + F(-9, 9), z]); })];
        var whole = IntervalEngine.Solve(triangles, lines, Tolerance, 4);
        long low = whole.EstimatedBytes / 2, high = whole.EstimatedBytes * 4;
        while (high - low > whole.EstimatedBytes / 50)
        {
            var middle = (low + high) / 2;
            try { IntervalEngine.Solve(triangles, lines, Tolerance, 4, middle); high = middle; } catch (Exception e) when (MemoryRefusal.Is(e)) { low = middle; }
        }
        Assert.True(high < whole.EstimatedBytes * 1.25, $"needs {high / (double)whole.EstimatedBytes:F2} times the estimate");
    }

    [Fact] public void LinesStackedOnTheSidesOfTrianglesAreNotCutForever()
    {
        // Furniture seen edge-on at floor level: many lines at one height, each at its own depth, and faces that all start there,
        // less than the rounding allowance above it: they hide the lines, but never cover the whole box round them.
        var random = new Random(3); double F(double lo, double hi) => lo + random.NextDouble() * (hi - lo);
        Triangle[] faces = [.. Enumerable.Range(0, 300).Select(i => { double x = F(0, 900), z = F(0, 400); const double y = 2.5e-5; return Tri(i, x, y, z, x + F(20, 100), y, z, x + F(0, 100), F(1, 20), z); })];
        IntervalLine[] lines = [.. Enumerable.Range(0, 600).Select(_ => { double x = F(0, 900), z = F(0, 400); return new IntervalLine([x, 0, z, x + F(20, 100), 0, z]); })];
        // The hidden stretches are what grows with needless cuts. They take a few times the tables, not hundreds of times.
        var free = IntervalEngine.Solve(faces, lines, Tolerance, 1); var solved = IntervalEngine.Solve(faces, lines, Tolerance, 1, free.EstimatedBytes * 20);
        // The plain rule has no rounding allowance, so it is asked just inside the faces.
        IntervalLine Inside(IntervalLine l) => l with { Points = [l.Points[0], 2.6e-5, l.Points[2], l.Points[3], 2.6e-5, l.Points[5]] };
        for (var i = 0; i < lines.Length; i++) Assert.Equal(Plain(faces, Inside(lines[i])).Sum(h => h.B - h.A) * Length(lines[i]), solved.Pieces.Where(p => p.Line == i && !p.Visible).Sum(p => p.To - p.From) * Length(lines[i]), 2);
    }

    [Fact] public void AViewGetsTheFinestMeshThatFits()
    {
        // The engine itself refuses the fine mesh, from parallel work too, and has room for the coarse one.
        IntervalLine[] lines = [new([0, 5, 0, 900, 5, 0])]; List<double> asked = [];
        IntervalResult Draw(double mesh, long budget)
        {
            asked.Add(mesh); var count = (int)(1000 / mesh); return IntervalEngine.Solve([.. Enumerable.Range(0, count).Select(i => Tri(0, i * .1, 0, 9, i * .1 + 1, 0, 9, i * .1, 9, 9))], lines, Tolerance, 4, budget);
        }
        var need = Draw(.1, long.MaxValue).EstimatedBytes; asked.Clear();
        var fine = IntervalPolicy.WithinMemory(.1, 1, m => Draw(m, need * 2)); Assert.False(fine.Coarser); Assert.Equal([.1], asked); asked.Clear();
        var coarse = IntervalPolicy.WithinMemory(.1, 1, m => Draw(m, need / 2)); Assert.True(coarse.Coarser); Assert.Equal([.1, .2, .4], asked); asked.Clear();
        Assert.True(MemoryRefusal.Is(Record.Exception(() => IntervalPolicy.WithinMemory(.1, 1, m => Draw(m, 1000)))!)); Assert.Equal([.1, .2, .4, .8], asked); asked.Clear();
        // A very fine document tolerance first gives way to 0.1 mm. Here the document is in metres.
        Assert.True(MemoryRefusal.Is(Record.Exception(() => IntervalPolicy.WithinMemory(1e-6, 1000, m => Draw(m * 1000, 1000)))!)); Assert.Equal([.001, .1, .2, .4, .8], asked.Select(m => Math.Round(m, 9))); asked.Clear();
        Assert.True(MemoryRefusal.Is(Record.Exception(() => IntervalPolicy.WithinMemory(.075, 1, m => Draw(m, 1000)))!)); Assert.Equal([.075, .1, .2, .4, .8], asked); asked.Clear();
        Assert.False(MemoryRefusal.Is(new AggregateException(new MemoryRefusal("full"), new InvalidOperationException("other")))); Assert.False(MemoryRefusal.Is(new NotSupportedException()));
        Assert.Throws<InvalidOperationException>(() => IntervalPolicy.WithinMemory<int>(.1, 1, m => { asked.Add(m); throw new InvalidOperationException(); })); Assert.Single(asked);
    }

    [Fact] public void AShortEdgeBehindAWallIsHiddenInALargeSite()
    {
        Assert.Equal(.08, Hidden([Tri(0, -10, -10, 100, 100, -10, 100, -10, 100, 100)], new([10, 10, 0, 10.08, 10, 0]), new([0, 0, 0, 1e10, 0, 0])), 6);
    }

    [Fact] public void FarAwayLinesDoNotMakeTheOthersSearchLonger()
    {
        // A block of 100 by 100 small plates, then the same with a boundary 10,000 times wider.
        List<Triangle> triangles = []; List<IntervalLine> lines = [];
        for (var i = 0; i < 100; i++) for (var j = 0; j < 100; j++)
        {
            triangles.Add(Tri(0, i, j, 5, i + .9, j, 5, i, j + .9, 5)); triangles.Add(Tri(0, i + .9, j, 5, i + .9, j + .9, 5, i, j + .9, 5));
            lines.Add(new([i, j + .5, 0, i + 1, j + .5, 0])); lines.Add(new([i + .5, j, 0, i + .5, j + 1, 0]));
        }
        const double r = 5e5; IntervalLine[] boundary = [new([-r, -r, -9, r, -r, -9]), new([r, -r, -9, r, r, -9]), new([r, r, -9, -r, r, -9]), new([-r, r, -9, -r, -r, -9])];
        var near = IntervalEngine.Solve([.. triangles], lines, Tolerance, 1); var far = IntervalEngine.Solve([.. triangles], [.. lines, .. boundary], Tolerance, 1);
        Assert.True(near.Visits < lines.Count * 60 && far.Visits < near.Visits * 1.5, $"{near.Visits} visits, {far.Visits} with the boundary");
        Assert.Equal(near.Pieces.Length + 4, far.Pieces.Length);
        foreach (var (a, b) in near.Pieces.Zip(far.Pieces)) Assert.True(a.Line == b.Line && a.Visible == b.Visible && Math.Abs(a.From - b.From) < 1e-3 && Math.Abs(a.To - b.To) < 1e-3, $"{a} {b}");
        // The box of a line across the block holds every plate, but the line goes only to those along its way.
        var across = IntervalEngine.Solve([.. triangles], [new([0, 1, 0, 99, 100, 0])], Tolerance, 1);
        Assert.True(across.Pieces.Length > 150 && across.Visits < 1200, $"{across.Pieces.Length} pieces, {across.Visits} visits");
    }

    /// <summary>Lines and faces that often lie about the tolerance apart, some steep, some a line's own, with lines enough to split boxes.
    /// With outlines every line is one, often on the same face as half of the triangles.</summary>
    private static (Triangle[] Triangles, IntervalLine[] Lines) Tangle(int seed, int faces, bool outlines = false)
    {
        var random = new Random(seed); double F(double lo, double hi) => lo + random.NextDouble() * (hi - lo);
        var triangles = Enumerable.Range(0, faces).Select(_ =>
        {
            double x = F(-20, 100), y = F(-20, 100), size = random.Next(faces / 20) == 0 ? 300 : F(2, 60) * Math.Sqrt(60d / faces), z = F(-.5, 2), steep = random.Next(8) == 0 ? F(5, 6000) : random.Next(3) == 0 ? 1 : .01, a = F(-1, 1) * steep, b = F(-1, 1) * steep;
            double[] p = [.. Enumerable.Range(0, 3).SelectMany(_ => { double u = x + F(-1, 1) * size, v = y + F(-1, 1) * size; return new[] { u, v, z + a * (u - x) + b * (v - y) }; })];
            return Tri(random.Next(outlines ? 2 : 10), p);
        }).ToArray();
        var lines = Enumerable.Range(0, 60).Select(_ =>
        {
            double x = F(0, 100), y = F(0, 100), size = random.Next(2) == 0 ? 8 : 100;
            double[] p = [x, y, F(-.5, 1), x + F(-1, 1) * size, y + F(-1, 1) * size, F(-.5, 1)]; if (outlines && random.Next(2) == 0) p[3] = x; // its sides lie outside its box
            return outlines ? new IntervalLine(p, random.Next(3) - 1, -1, F(.1, 2), true) : new IntervalLine(p, random.Next(12) - 1, random.Next(12) - 1, random.Next(2) * .1, random.Next(2) == 0);
        }).ToArray();
        return (triangles, lines);
    }
    /// <summary>The rule itself, for every line against every triangle: no boxes, no order, nothing left out.</summary>
    private static List<(double A, double B)> Plain(Triangle[] triangles, IntervalLine line)
    {
        double length = Length(line), step = line.OwnError / Math.Sqrt(Math.Pow(line.Points[3] - line.Points[0], 2) + Math.Pow(line.Points[4] - line.Points[1], 2));
        var outline = line.Outline && line.OwnError > 0; List<(double A, double B)> found = [], over = [], left = [], right = [];
        Each(line.Points, 0); if (outline) { Each(Beside(step), 1); Each(Beside(-step), 2); }
        // Its own face hides an outline only where it is in front of the line and of both its sides.
        found.AddRange(from a in over from b in left from c in right let lo = Math.Max(a.A, Math.Max(b.A, c.A)) let hi = Math.Min(a.B, Math.Min(b.B, c.B)) where lo < hi select (lo, hi));
        return [.. Union(found).Where(s => (s.B - s.A) * length > .005)];
        double[] Beside(double by) { var q = line.Points; double x = -(q[4] - q[1]) * by, y = (q[3] - q[0]) * by; return [q[0] + x, q[1] + y, q[2], q[3] + x, q[4] + y, q[5]]; }
        void Each(double[] p, int place) { foreach (var t in triangles)
        {
            double[] xs = [t.A.X, t.B.X, t.C.X], ys = [t.A.Y, t.B.Y, t.C.Y], zs = [t.A.Z, t.B.Z, t.C.Z];
            double area = (xs[1] - xs[0]) * (ys[2] - ys[0]) - (ys[1] - ys[0]) * (xs[2] - xs[0]);
            double[] Weights(int e) => [.. Enumerable.Range(0, 3).Select(i => { int j = (i + 1) % 3, k = (i + 2) % 3; return ((xs[j] - p[e]) * (ys[k] - p[e + 1]) - (ys[j] - p[e + 1]) * (xs[k] - p[e])) / area; })];
            double[] w0 = Weights(0), w1 = Weights(3); double lo = 0, hi = 1;
            bool Where(double at0, double at1, ref double a, ref double b)
            {
                if (at0 < 0 && at1 < 0) return false;
                if (at0 < 0) a = Math.Max(a, at0 / (at0 - at1)); else if (at1 < 0) b = Math.Min(b, at0 / (at0 - at1));
                return a < b;
            }
            if (!Enumerable.Range(0, 3).All(i => Where(w0[i], w1[i], ref lo, ref hi))) continue;
            double gap0 = w0.Zip(zs).Sum(q => q.First * q.Second) - p[2], gap1 = w1.Zip(zs).Sum(q => q.First * q.Second) - p[5];
            double dx = ((zs[1] - zs[0]) * (ys[2] - ys[0]) - (zs[2] - zs[0]) * (ys[1] - ys[0])) / area, dy = ((xs[1] - xs[0]) * (zs[2] - zs[0]) - (xs[2] - xs[0]) * (zs[1] - zs[0])) / area, slope = Math.Sqrt(1 + dx * dx + dy * dy);
            double least = Math.Max(Tolerance * 1e-3, Tolerance * 2e-4 * slope), sink = Math.Abs(gap1 - gap0) / length; var own = line.OwnError > 0 && (line.FaceA < 0 || t.Face == line.FaceA || t.Face == line.FaceB);
            var needed = Math.Max(least, own ? Tolerance : Tolerance - 4 * Tolerance * sink);
            if (!Where(gap0 - needed, gap1 - needed, ref lo, ref hi)) continue;
            if (place > 0) { if (own) (place == 1 ? left : right).Add((lo, hi)); continue; }
            if (!own || outline) { (own ? over : found).Add((lo, hi)); continue; }
            // An edge's own facet: only where the edge is further from its plane than its error, or that much below its lowest corner.
            double a = lo, b = hi, under = zs.Min() - line.OwnError;
            if (Where(gap0 / slope - line.OwnError, gap1 / slope - line.OwnError, ref a, ref b)) found.Add((a, b));
            if (Where(under - p[2], under - p[5], ref lo, ref hi)) found.Add((lo, hi));
        } }
        List<(double A, double B)> Union(IEnumerable<(double A, double B)> parts)
        {
            List<(double A, double B)> all = [];
            foreach (var (a, b) in parts.Order()) if (all.Count == 0 || a > all[^1].B + .005 / length) all.Add((a, b)); else all[^1] = (all[^1].A, Math.Max(all[^1].B, b));
            return all;
        }
    }
    /// <summary>Length hidden in the first and not in the second.</summary>
    private static double Beyond(IEnumerable<(double A, double B)> first, IEnumerable<(double A, double B)> second)
    { var other = second.ToArray(); return first.Sum(f => f.B - f.A - other.Sum(s => Math.Max(0, Math.Min(f.B, s.B) - Math.Max(f.A, s.A)))); }

    [Theory] [InlineData(1, 60, 60)] [InlineData(1000, 3000, 4)] [InlineData(2000, 60, 60, true)] [InlineData(3000, 600, 12, true)]
    public void LeavingWorkOutNeverChangesTheAnswer(int seed, int faces, int scenes, bool outlines = false)
    {
        double hidden = 0; int split = 0;
        for (var s = 0; s < scenes; s++)
        {
            var (triangles, lines) = Tangle(seed + s, faces, outlines); var result = IntervalEngine.Solve(triangles, lines, Tolerance, 4); var by = result.Pieces.Where(p => !p.Visible).ToLookup(p => p.Line, p => (p.From, p.To));
            for (var i = 0; i < lines.Length; i++)
            {
                var plain = Plain(triangles, lines[i]); double more = Beyond(by[i], plain) * Length(lines[i]), less = Beyond(plain, by[i]) * Length(lines[i]);
                Assert.True(more < .02 && less < .02, $"scene {seed + s} line {i}: {more:F4} mm too much hidden, {less:F4} mm too little");
                if (outlines) // alone, so that no other line widens its box
                {
                    var alone = Solve(triangles, lines[i]).Where(p => !p.Visible).Select(p => (p.From, p.To)).ToArray(); more = Beyond(alone, plain) * Length(lines[i]); less = Beyond(plain, alone) * Length(lines[i]);
                    Assert.True(more < .02 && less < .02, $"scene {seed + s} line {i} alone: {more:F4} mm too much hidden, {less:F4} mm too little");
                }
                hidden += by[i].Sum(p => p.To - p.From); split += by[i].Count();
            }
        }
        Assert.InRange(hidden, .1 * scenes * 60, .98 * scenes * 60); Assert.True(split > scenes * 20);
    }

    /// <summary>Drawings that are kept are compared by IntervalPolicy.Identity, which must change when a single bit of a piece does.</summary>
    [Theory] [InlineData(5000, 60, 40, false, "420867DE51E7BDD0")] [InlineData(5100, 2000, 8, false, "58D9F258C2D5D62B")] [InlineData(5200, 300, 24, true, "26A15006645FFA06")]
    public void NoBitChangesWithoutANewIdentity(int seed, int faces, int scenes, bool outlines, string digest)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var s = 0; s < scenes; s++)
        {
            var (triangles, lines) = Tangle(seed + s, faces, outlines); var through = lines[s] with { Points = [.. lines.SelectMany(l => l.Points)] }; // one long line through the ends of all
            var pieces = IntervalEngine.Solve(triangles, [.. lines, through], Tolerance, 1 + s % 4).Pieces;
            new Random(s).Shuffle(triangles); Assert.Equal(pieces, IntervalEngine.Solve(triangles, [.. lines, through], Tolerance, 4).Pieces); // in any order
            foreach (var p in pieces)
                hash.AppendData(MemoryMarshal.AsBytes<long>([p.Line, p.Visible ? 1 : 0, BitConverter.DoubleToInt64Bits(p.From), BitConverter.DoubleToInt64Bits(p.To)]));
        }
        Assert.Equal(digest, Convert.ToHexString(hash.GetHashAndReset())[..16]);
    }

    [Theory] [InlineData(1, 60, 150)] [InlineData(1000, 1500, 10)] [InlineData(2000, 60, 60, true)]
    public void OneMoreSurfaceNeverBringsALineBack(int seed, int faces, int scenes, bool outlines = false)
    {
        for (var s = 0; s < scenes; s++)
        {
            var (triangles, lines) = Tangle(seed + s, faces, outlines); var random = new Random(s);
            ILookup<int, (double, double)> Dark(Triangle[] t) => IntervalEngine.Solve(t, lines, Tolerance, 4).Pieces.Where(p => !p.Visible).ToLookup(p => p.Line, p => (p.From, p.To));
            var after = Dark(triangles);
            foreach (var fewer in new[] { triangles[..^1], triangles[1..], [.. triangles.Where(_ => random.Next(2) == 0)] })
            {
                var before = Dark(fewer);
                for (var i = 0; i < lines.Length; i++) { var back = Beyond(before[i], after[i]) * Length(lines[i]); Assert.True(back < 1e-6, $"scene {seed + s} line {i}: {back:G3} mm came back"); }
            }
        }
    }
}
