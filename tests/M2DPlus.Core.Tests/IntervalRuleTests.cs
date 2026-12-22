using M2DPlus.Core.Experimental.IntervalVisibility;
using Xunit;
using static M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer;

namespace M2DPlus.Core.Tests;

/// <summary>What may and may not hide a line, one case for each fault the independent review of 2026-12-22 found in the engine.</summary>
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

    [Fact] public void ASteepOwnFacetHidesWhatLiesDeeperThanTheFacet()
    {
        // A facet as near an outline: half a millimetre wide and 25 deep, so 0.1 mm sideways is 5 mm in depth.
        Triangle[] facet = [Tri(0, 9.5, 0, 2, 10, 0, 27, 9.5, 100, 2), Tri(0, 10, 0, 27, 10, 100, 27, 9.5, 100, 2)];
        IntervalLine At(double z, double error = .1) => new([9.55, 10, z, 9.55, 90, z], 0, -1, error);
        Assert.Equal(80, Hidden(facet, At(0)), 3);    // 4.5 behind it, and 2 below its lowest corner
        Assert.Equal(0, Hidden(facet, At(3)), 3);     // beside the facet, 0.03 from it
        Assert.Equal(80, Hidden(facet, At(3, .01)), 3);
        // A line that dives past the facet's lowest corner is hidden from there.
        Assert.Equal(48, Hidden(facet, new IntervalLine([9.55, 10, 3.9, 9.55, 90, -1.1], 0, -1, .1)) * 80 / Math.Sqrt(80 * 80 + 25), 0);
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
        // Hidden from where it is the tolerance behind, and for twice the tolerance before that.
        var expected = 1000 * .1 / .599 + 1;
        foreach (var plate in new[] { whole, Plate(0, 1000), Plate(0, 500, 1000), Plate(0, 833, 1000), Plate(0, 832.9, 833.2, 833.21, 1000) }) Assert.Equal(expected, Hidden(plate, Sinking(.6)), 3);
        Assert.Equal(0, Hidden(whole, Sinking(.4999)));
        Assert.InRange(Hidden(whole, Sinking(.5001)), .1, 1.3);
        // An edge that goes behind a face at an ordinary angle disappears where it meets the face.
        Assert.Equal(500 * Math.Sqrt(2), Hidden(whole, new IntervalLine([0, 50, 500, 1000, 50, -500])), 2);
    }

    [Fact] public void AShortEdgeBehindAWallIsHiddenInALargeSite()
    {
        Assert.Equal(.08, Hidden([Tri(0, -10, -10, 100, 100, -10, 100, -10, 100, 100)], new([10, 10, 0, 10.08, 10, 0]), new([0, 0, 0, 1e10, 0, 0])), 6);
    }

    [Fact] public void FarAwayLinesDoNotPutTheWholeDrawingIntoOneCell()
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
        Assert.True(near.Cells > 40 && far.Cells * 2 > near.Cells, $"{near.Cells} cells with work, {far.Cells} with the boundary");
        Assert.Equal(near.Pieces.Length + 4, far.Pieces.Length);
        foreach (var (a, b) in near.Pieces.Zip(far.Pieces)) Assert.True(a.Line == b.Line && a.Visible == b.Visible && Math.Abs(a.From - b.From) < 1e-3 && Math.Abs(a.To - b.To) < 1e-3, $"{a} {b}");
    }

    /// <summary>Lines and faces that often lie about the tolerance apart, some steep, some a line's own, with lines enough to split boxes.</summary>
    private static (Triangle[] Triangles, IntervalLine[] Lines) Tangle(int seed, int faces)
    {
        var random = new Random(seed); double F(double lo, double hi) => lo + random.NextDouble() * (hi - lo);
        var triangles = Enumerable.Range(0, faces).Select(_ =>
        {
            double x = F(-20, 100), y = F(-20, 100), size = random.Next(faces / 20) == 0 ? 300 : F(2, 60) * Math.Sqrt(60d / faces), z = F(-.5, 2), steep = random.Next(8) == 0 ? F(5, 6000) : random.Next(3) == 0 ? 1 : .01, a = F(-1, 1) * steep, b = F(-1, 1) * steep;
            double[] p = [.. Enumerable.Range(0, 3).SelectMany(_ => { double u = x + F(-1, 1) * size, v = y + F(-1, 1) * size; return new[] { u, v, z + a * (u - x) + b * (v - y) }; })];
            return Tri(random.Next(10), p);
        }).ToArray();
        var lines = Enumerable.Range(0, 60).Select(_ =>
        {
            double x = F(0, 100), y = F(0, 100), size = random.Next(2) == 0 ? 8 : 100;
            return new IntervalLine([x, y, F(-.5, 1), x + F(-1, 1) * size, y + F(-1, 1) * size, F(-.5, 1)], random.Next(12) - 1, random.Next(12) - 1, random.Next(2) * .1);
        }).ToArray();
        return (triangles, lines);
    }
    /// <summary>The rule itself, for every line against every triangle: no boxes, no order, nothing left out.</summary>
    private static List<(double A, double B)> Plain(Triangle[] triangles, IntervalLine line)
    {
        var p = line.Points; double length = Length(line); List<(double A, double B, bool Sure)> found = [];
        foreach (var t in triangles)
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
            double least = Math.Max(Tolerance * 1e-3, Tolerance * 2e-4 * slope), own = t.Face == line.FaceA || t.Face == line.FaceB ? line.OwnError * slope : 0, bottom = zs.Min() - line.OwnError;
            void Add(double a, double b, double beyond, bool sure) { if (Where(gap0 - beyond, gap1 - beyond, ref a, ref b)) found.Add((a, b, sure)); }
            Add(lo, hi, Math.Max(least, own), false); Add(lo, hi, Math.Max(Math.Max(least, own), Tolerance), true);
            if (own > least && Where(bottom - p[2], bottom - p[5], ref lo, ref hi)) { Add(lo, hi, least, false); Add(lo, hi, Math.Max(least, Tolerance), true); }
        }
        List<(double A, double B)> Union(IEnumerable<(double A, double B)> parts)
        {
            List<(double A, double B)> all = [];
            foreach (var (a, b) in parts.Order()) if (all.Count == 0 || a > all[^1].B + .005 / length) all.Add((a, b)); else all[^1] = (all[^1].A, Math.Max(all[^1].B, b));
            return all;
        }
        var any = Union(found.Select(f => (f.A, f.B))); var reach = 2 * Tolerance / length;
        return Union(Union(found.Where(f => f.Sure).Select(f => (f.A, f.B))).Where(s => (s.B - s.A) * length > .005).Select(s => { var near = any.First(a => a.B >= s.B); return (Math.Max(near.A, s.A - reach), Math.Min(near.B, s.B + reach)); }));
    }
    /// <summary>Length hidden in the first and not in the second.</summary>
    private static double Beyond(IEnumerable<(double A, double B)> first, IEnumerable<(double A, double B)> second)
    { var other = second.ToArray(); return first.Sum(f => f.B - f.A - other.Sum(s => Math.Max(0, Math.Min(f.B, s.B) - Math.Max(f.A, s.A)))); }

    [Theory] [InlineData(1, 60, 60)] [InlineData(1000, 3000, 4)]
    public void LeavingWorkOutNeverChangesTheAnswer(int seed, int faces, int scenes)
    {
        double hidden = 0; int split = 0;
        for (var s = 0; s < scenes; s++)
        {
            var (triangles, lines) = Tangle(seed + s, faces); var result = IntervalEngine.Solve(triangles, lines, Tolerance, 4); var by = result.Pieces.Where(p => !p.Visible).ToLookup(p => p.Line, p => (p.From, p.To));
            for (var i = 0; i < lines.Length; i++)
            {
                var plain = Plain(triangles, lines[i]); double more = Beyond(by[i], plain) * Length(lines[i]), less = Beyond(plain, by[i]) * Length(lines[i]);
                Assert.True(more < .02 && less < .02, $"scene {seed + s} line {i}: {more:F4} mm too much hidden, {less:F4} mm too little");
                hidden += by[i].Sum(p => p.To - p.From); split += by[i].Count();
            }
        }
        Assert.InRange(hidden, .1 * scenes * 60, .98 * scenes * 60); Assert.True(split > scenes * 20);
    }

    [Theory] [InlineData(1, 60, 150)] [InlineData(1000, 1500, 10)]
    public void OneMoreSurfaceNeverBringsALineBack(int seed, int faces, int scenes)
    {
        for (var s = 0; s < scenes; s++)
        {
            var (triangles, lines) = Tangle(seed + s, faces); var random = new Random(s);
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
