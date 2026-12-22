using M2DPlus.Core.Experimental;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;
using Xunit;
using static M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer;

namespace M2DPlus.Core.Tests;

/// <summary>Small scenes whose answers are known by hand or from an independent ray/box test. View space: larger Z is nearer.</summary>
public sealed class IntervalVisibilityTests
{
    private const double Tolerance = .01;
    private readonly record struct Solid(double X0, double Y0, double Z0, double X1, double Y1, double Z1)
    {
        public Solid Grow(double d) => new(X0 - d, Y0 - d, Z0 - d, X1 + d, Y1 + d, Z1 + d);
        /// <summary>Four edges along X, four along Y, four along Z, low corner first.</summary>
        public IEnumerable<double[]> Edges()
        {
            foreach (var z in new[] { Z0, Z1 }) foreach (var y in new[] { Y0, Y1 }) yield return [X0, y, z, X1, y, z];
            foreach (var z in new[] { Z0, Z1 }) foreach (var x in new[] { X0, X1 }) yield return [x, Y0, z, x, Y1, z];
            foreach (var y in new[] { Y0, Y1 }) foreach (var x in new[] { X0, X1 }) yield return [x, y, Z0, x, y, Z1];
        }
    }
    /// <summary>World axes of the view: right, up, towards the viewer.</summary>
    private sealed record View(double[] X, double[] Y, double[] Z)
    {
        public static readonly View Top = new([1, 0, 0], [0, 1, 0], [0, 0, 1]);
        public static View Towards(double a, double b, double c)
        {
            var l = Math.Sqrt(a * a + b * b + c * c); double[] z = [a / l, b / l, c / l]; var m = Math.Sqrt(z[0] * z[0] + z[1] * z[1]);
            double[] x = [-z[1] / m, z[0] / m, 0]; return new(x, [z[1] * x[2] - z[2] * x[1], z[2] * x[0] - z[0] * x[2], z[0] * x[1] - z[1] * x[0]], z);
        }
        public double[] Project(double[] p) => [.. Enumerable.Range(0, p.Length / 3).SelectMany(i => new[] { X, Y, Z }.Select(a => a[0] * p[3 * i] + a[1] * p[3 * i + 1] + a[2] * p[3 * i + 2]))];
    }
    private sealed class Scene(View view)
    {
        public List<Triangle> Triangles { get; } = []; public List<IntervalLine> Lines { get; } = [];
        private int _faces;
        public Scene Quad(params double[] q)
        {
            var p = view.Project(q); Vertex V(int i) => new(p[3 * i], p[3 * i + 1], p[3 * i + 2]);
            Triangles.Add(new(V(0), V(1), V(2), _faces)); Triangles.Add(new(V(0), V(2), V(3), _faces++)); return this;
        }
        public Scene Line(params double[] p) { Lines.Add(new(view.Project(p))); return this; }
        public Scene Box(double x0, double y0, double z0, double x1, double y1, double z1) => Box(new Solid(x0, y0, z0, x1, y1, z1));
        public Scene Box(Solid b)
        {
            foreach (var z in new[] { b.Z0, b.Z1 }) Quad(b.X0, b.Y0, z, b.X1, b.Y0, z, b.X1, b.Y1, z, b.X0, b.Y1, z);
            foreach (var y in new[] { b.Y0, b.Y1 }) Quad(b.X0, y, b.Z0, b.X1, y, b.Z0, b.X1, y, b.Z1, b.X0, y, b.Z1);
            foreach (var x in new[] { b.X0, b.X1 }) Quad(x, b.Y0, b.Z0, x, b.Y1, b.Z0, x, b.Y1, b.Z1, x, b.Y0, b.Z1);
            foreach (var e in b.Edges()) Line(e);
            return this;
        }
        public IntervalPiece[] Solve(int threads = 4, double tolerance = Tolerance) => IntervalEngine.Solve([.. Triangles], Lines, tolerance, threads).Pieces;
        public void Expect(int line, params (double From, double To, bool Visible)[] want)
        {
            var got = Solve().Where(p => p.Line == line).ToArray();
            Assert.True(got.Length == want.Length && got.Zip(want).All(z => Math.Abs(z.First.From - z.Second.From) < 1e-6 &&
                Math.Abs(z.First.To - z.Second.To) < 1e-6 && z.First.Visible == z.Second.Visible), $"line {line}: " + string.Join(' ', got));
        }
    }
    private static Scene Top() => new(View.Top);
    // A bar from x = -10 to 20 below everything else; its edge 2 of the four along X is the one looked at.
    private static readonly Solid Bar = new(-10, 2, -5, 20, 4, -4);
    private const double Third = 1.0 / 3;

    [Fact] public void BoxesHideExactlyTheStretchBelowThem()
    {
        Top().Box(0, 0, 0, 10, 10, 10).Box(Bar).Expect(14, (0, Third, true), (Third, 2 * Third, false), (2 * Third, 1, true));
        // Separate layers and touching neighbours: the union, with no hairline between them.
        Top().Box(0, 0, 0, 10, 10, 10).Box(Bar).Box(5, 0, 20, 14, 10, 21).Expect(14, (0, Third, true), (Third, .8, false), (.8, 1, true));
        Top().Box(0, 0, 0, 5, 10, 10).Box(Bar).Box(5, 0, 0, 14, 10, 10).Expect(14, (0, Third, true), (Third, .8, false), (.8, 1, true));
        // Interpenetrating: the upper edge of the post inside the block shows only outside it.
        Top().Box(0, 0, 0, 10, 10, 10).Box(5, 4, 2, 15, 6, 8).Expect(14, (0, .5, false), (.5, 1, true));
    }

    [Fact] public void FlushEdgesStayVisibleAndOnlyMoreThanTheToleranceHides()
    {
        // Flush tops: the edges of both boxes, also the shared one, which is there twice.
        var flush = Top().Box(0, 0, 0, 5, 10, 10).Box(5, 0, 0, 14, 10, 10);
        foreach (var line in new[] { 2, 3, 6, 7, 14, 15, 18, 19 }) flush.Expect(line, (0, 1, true));
        Top().Box(0, 0, 0, 10, 10, 10).Line(-5, 5, 10, 15, 5, 10).Expect(12, (0, 1, true));
        Top().Box(0, 0, 0, 10, 10, 10).Line(-5, 5, 9.995, 15, 5, 9.995).Expect(12, (0, 1, true));
        Top().Box(0, 0, 0, 10, 10, 10).Line(-5, 5, 9.98, 15, 5, 9.98).Expect(12, (0, .25, true), (.25, .75, false), (.75, 1, true));
    }

    [Fact] public void HolesShowWhatIsBehindAndLinesEmergeWhereTheyPassThroughAFace()
    {
        static Scene Plate() => Top().Quad(0, 0, 5, 10, 0, 5, 10, 4, 5, 0, 4, 5).Quad(0, 6, 5, 10, 6, 5, 10, 10, 5, 0, 10, 5)
            .Quad(0, 4, 5, 4, 4, 5, 4, 6, 5, 0, 6, 5).Quad(6, 4, 5, 10, 4, 5, 10, 6, 5, 6, 6, 5);
        Plate().Line(0, 5, 0, 10, 5, 0).Expect(0, (0, .4, false), (.4, .6, true), (.6, 1, false));
        Plate().Line(1, 5, 0, 9, 5, 10).Expect(0, (0, .375, false), (.375, 1, true));
        Top().Quad(0, 0, 5, 10, 0, 5, 10, 10, 5, 0, 10, 5).Line(1, 5, 0, 9, 5, 10).Expect(0, (0, .5, false), (.5, 1, true));
        // A 0.2 mm slit and a 0.3 mm strip: nothing is too short to be seen.
        Top().Quad(0, 0, 9, 500, 0, 9, 500, 9, 9, 0, 9, 9).Quad(500.2, 0, 9, 1000, 0, 9, 1000, 9, 9, 500.2, 9, 9).Line(0, 5, 0, 1000, 5, 0)
            .Expect(0, (0, .5, false), (.5, .5002, true), (.5002, 1, false));
        Top().Quad(400, 0, 9, 400.3, 0, 9, 400.3, 9, 9, 400, 9, 9).Line(0, 5, 0, 1000, 5, 0).Expect(0, (0, .4, true), (.4, .4003, false), (.4003, 1, true));
    }

    [Fact] public void PointsAndLinesTowardsTheViewerGetOneAnswer()
    {
        static Scene Block() => Top().Box(0, 0, 0, 10, 10, 10);
        Block().Line(5, 5, 1, 5, 5, 9).Expect(12, (0, 1, false));
        Block().Line(15, 5, 1, 15, 5, 9).Expect(12, (0, 1, true));
        Block().Line(5, 5, 9.7).Expect(12, (0, 1, false));
        Block().Line(5, 5, 10).Expect(12, (0, 1, true));
        Block().Line(5, 5, 10.3).Expect(12, (0, 1, true));
        Block().Line(15, 5, 0).Expect(12, (0, 1, true));
        Top().Quad(0, 0, 5, 9, 0, 5, 9, 9, 5, 0, 9, 5).Line(4, 4, 1).Expect(0, (0, 1, false)); // a drawing with no extent at all
        Top().Line(4, 4, 1).Expect(0, (0, 1, true));
    }

    [Fact] public void PolylinesReportFractionsOfTheirWholeLength()
    {
        // Down 10, right 20, up 10. The plate covers the middle 10 of the horizontal leg.
        Top().Quad(5, -1, 9, 15, -1, 9, 15, 1, 9, 5, 1, 9).Line(0, 10, 0, 0, 0, 0, 20, 0, 0, 20, 10, 0).Expect(0, (0, .375, true), (.375, .625, false), (.625, 1, true));
    }

    [Fact] public void SurveyCoordinatesAndWindingChangeNothing()
    {
        const double x = 5e6, y = 4e6;
        Top().Box(x, y, 0, x + 10, y + 10, 10).Box(new(x - 10, y + 2, -5, x + 20, y + 4, -4)).Expect(14, (0, Third, true), (Third, 2 * Third, false), (2 * Third, 1, true));
        var scene = Top().Box(0, 0, 0, 10, 10, 10).Box(Bar); var expected = scene.Solve();
        for (var i = 0; i < scene.Triangles.Count; i++) { var t = scene.Triangles[i]; scene.Triangles[i] = new(t.A, t.C, t.B, t.Face); }
        Assert.Equal(expected.Select(p => (p.Line, Math.Round(p.From, 9), Math.Round(p.To, 9), p.Visible)), scene.Solve().Select(p => (p.Line, Math.Round(p.From, 9), Math.Round(p.To, 9), p.Visible)));
    }

    [Fact] public void ALineIsHiddenByItsOwnFaceOnlyBeyondItsOwnError()
    {
        // The facet lies 0.05 in front of a line that belongs to it, as at the wall of a round hole.
        Triangle[] facet = [new(new(0, 0, 5.05), new(10, 0, 5.05), new(0, 10, 5.05), 3)];
        bool Visible(IntervalLine line) => Assert.Single(IntervalEngine.Solve(facet, [line], Tolerance, 1).Pieces).Visible;
        double[] points = [1, 1, 5, 4, 4, 5];
        Assert.False(Visible(new(points)));
        Assert.False(Visible(new(points, 2, 4, .1)));
        Assert.True(Visible(new(points, 3, -1, .1))); Assert.True(Visible(new(points, -1, 3, .1)));
        Assert.False(Visible(new(points, 3, -1, .04)));
        Assert.False(Visible(new([1, 1, 4.9, 4, 4, 4.9], 3, -1, .1))); // the far side of a face that wraps round
    }

    [Fact] public void TheRimsOfARoundHoleSurviveFacetsThatDoNotRunThroughThem()
    {
        // A hole of radius 20 through a plate 60 thick, seen steeply. True circles against facets turned by a third of a step.
        const double radius = 20, high = 60, error = .1; var view = View.Towards(.2, -.3, 1);
        double[] Ring(int n, double turn, double z) => view.Project([.. Enumerable.Range(0, n + 1).SelectMany(k => { var a = 2 * Math.PI * (k % n + turn) / n; return new[] { radius * Math.Cos(a), radius * Math.Sin(a), z }; })]);
        var sides = (int)Math.Ceiling(Math.PI / Math.Acos(1 - error / radius)); var upper = Ring(sides, .33, high); var lower = Ring(sides, .33, 0);
        Vertex V(double[] p, int k) => new(p[3 * k], p[3 * k + 1], p[3 * k + 2]);
        var wall = Enumerable.Range(0, sides).SelectMany(k => new Triangle[] { new(V(upper, k), V(upper, k + 1), V(lower, k + 1), 1), new(V(upper, k), V(lower, k + 1), V(lower, k), 1) }).ToArray();
        // The lower rim shows where its ray leaves through the upper circle; the wall facets lean over it by up to the meshing error.
        IntervalPiece[] Rim(double own) => IntervalEngine.Solve(wall, [new(Ring(720, 0, 0), 1, -1, own)], Tolerance, 2).Pieces;
        double WronglyHidden(double own)
        {
            var rim = Rim(own);
            return Enumerable.Range(0, 7200).Count(i =>
            {
                double f = (i + .5) / 7200, a = 2 * Math.PI * f, x = radius * Math.Cos(a) + .2 * high, y = radius * Math.Sin(a) - .3 * high;
                return Math.Sqrt(x * x + y * y) < radius - .5 && !rim.First(p => f <= p.To).Visible;
            }) / 7200d;
        }
        Assert.Equal(0, WronglyHidden(error));
        Assert.True(WronglyHidden(0) > .02, $"control: {WronglyHidden(0):P2} without the own-face rule");
    }

    public static TheoryData<int, double, double, double> Fields => new() { { 0, 0, 0, 1 }, { 1, 0, 0, 1 }, { 2, 0, 0, 1 }, { 0, -1, -1, 1 }, { 1, -1, -1, 1 }, { 2, -1, -1, 1 }, { 0, .31, -.77, .52 }, { 1, .31, -.77, .52 }, { 2, .31, -.77, .52 } };
    [Theory] [MemberData(nameof(Fields))]
    public void BoxFieldsAgreeWithRaysAndNeverDependOnTheThreadCount(int kind, double a, double b, double c)
    {
        var solids = kind switch { 0 => Bricks(), 1 => Random(300, 1, 60, 0), _ => Random(300, 2, 40, 1) };
        var view = a == 0 && b == 0 ? View.Top : View.Towards(a, b, c); var scene = new Scene(view); foreach (var s in solids) scene.Box(s);
        var pieces = scene.Solve(8); var by = pieces.ToLookup(p => p.Line); var edges = solids.SelectMany(s => s.Edges()).ToArray(); int wrong = 0, decided = 0;
        Parallel.For(0, edges.Length, i =>
        {
            for (var s = 0; s < 11; s++)
            {
                double t = (s + .37) / 11; var e = edges[i]; double[] p = [e[0] + (e[3] - e[0]) * t, e[1] + (e[4] - e[1]) * t, e[2] + (e[5] - e[2]) * t];
                // Hidden only when slightly smaller boxes still hide it, visible only when slightly larger ones still do not.
                bool maybe = solids.Any(o => Hit(o.Grow(1e-6), p, view.Z, 1e-5)), sure = maybe && solids.Any(o => Hit(o.Grow(-1e-6), p, view.Z, .05));
                if (maybe != sure) continue;
                Interlocked.Increment(ref decided); if (by[i].First(q => t <= q.To).Visible == sure) Interlocked.Increment(ref wrong);
            }
        });
        Assert.Equal(0, wrong); Assert.True(decided > edges.Length * 3, $"{decided} samples decided");
        foreach (var threads in new[] { 1, 3, 8, 16 }) Assert.Equal(pieces, scene.Solve(threads));
        // Pieces cover each line once, from end to end.
        foreach (var line in by) { double at = 0; foreach (var p in line) { Assert.Equal(at, p.From); Assert.True(p.To > p.From); at = p.To; } Assert.Equal(1, at); }
    }

    [Fact] public void MemoryIsBoundedAndCancellationIsObserved()
    {
        var scene = Top(); foreach (var s in Random(2000, 3, 200, 0)) scene.Box(s); Triangle[] triangles = [.. scene.Triangles];
        var whole = IntervalEngine.Solve(triangles, scene.Lines, Tolerance, 1); Assert.True(whole.EstimatedBytes > 1_000_000);
        Assert.Equal(whole.EstimatedBytes, IntervalEngine.Solve(triangles, scene.Lines, Tolerance, 8).EstimatedBytes);
        // Too little for the tables, and enough for the tables but not for the work.
        foreach (var budget in new[] { 1000, whole.EstimatedBytes }) foreach (var threads in new[] { 1, 4 })
        {
            var error = Assert.ThrowsAny<Exception>(() => IntervalEngine.Solve(triangles, scene.Lines, Tolerance, threads, budget));
            Assert.All<Exception>(error is AggregateException many ? many.Flatten().InnerExceptions : new[] { error }, e => Assert.Contains("memory admission", Assert.IsType<MemoryRefusal>(e).Message));
        }
        Assert.Equal(whole.Pieces, IntervalEngine.Solve(triangles, scene.Lines, Tolerance, 4, 64 * RasterPolicy.MiB).Pieces);
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => IntervalEngine.Solve(triangles, scene.Lines, Tolerance, 1, token: cancel.Token));
        // Cancelled while it runs: the lines are read on the caller's thread, after the entry check.
        using var later = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => IntervalEngine.Solve(triangles, new CancellingList(scene.Lines, later), Tolerance, 4, token: later.Token));
    }
    private sealed class CancellingList(List<IntervalLine> lines, CancellationTokenSource cancel) : IReadOnlyList<IntervalLine>
    {
        public IntervalLine this[int index] => lines[index]; public int Count => lines.Count;
        public IEnumerator<IntervalLine> GetEnumerator() { cancel.Cancel(); return lines.GetEnumerator(); }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact] public void BadTrianglesHideNothingAndEmptyInputIsFine()
    {
        Vertex a = new(0, 0, 9), b = new(9, 0, 9), c = new(0, 9, 9); IntervalLine line = new([1, 1, 0, 3, 3, 0]);
        foreach (var bad in new Triangle[] { new(a, b, b, 0), new(a, b, new(4, 0, 9), 0), new(a, b, new(double.NaN, 9, 9), 0), new(a, b, new(0, 9, double.PositiveInfinity), 0), new(a, new(double.PositiveInfinity, 0, 9), c, 0) })
            Assert.True(Assert.Single(IntervalEngine.Solve([bad], [line], Tolerance, 1).Pieces).Visible);
        Assert.False(Assert.Single(IntervalEngine.Solve([new(a, b, c, -1)], [line], Tolerance, 1).Pieces).Visible); // "no face" is nobody's own face
        Assert.Empty(IntervalEngine.Solve([], [], Tolerance, 1).Pieces);
        Assert.True(Assert.Single(IntervalEngine.Solve([], [line], Tolerance, 1).Pieces).Visible);
        Assert.Throws<NotSupportedException>(() => IntervalEngine.Solve([new(a, b, c, 0)], [new([0, 0, 0, double.NaN, 0, 0])], Tolerance, 1));
    }

    private static Solid[] Bricks() => [.. from c in Enumerable.Range(0, 10) from i in Enumerable.Range(0, 8) from y in new[] { 0, 10 }
        let x = i * 20 + c % 2 * 10 select new Solid(x, y, c * 6, x + 20, y + 10, c * 6 + 6)];
    private static Solid[] Random(int count, int seed, double size, double snap)
    {
        var random = new Random(seed); double F(double lo, double hi) { var v = lo + random.NextDouble() * (hi - lo); return snap > 0 ? Math.Round(v / snap) * snap : v; }
        return [.. Enumerable.Range(0, count).Select(_ => { double x = F(0, size), y = F(0, size), z = F(0, size / 4); return new Solid(x, y, z, x + Math.Max(snap, F(.5, 9)), y + Math.Max(snap, F(.5, 9)), z + Math.Max(snap, F(.5, 9))); })];
    }
    private static bool Hit(Solid b, double[] p, double[] d, double from)
    {
        double lo = from, hi = double.MaxValue;
        bool Slab(double x, double v, double a, double c)
        {
            if (Math.Abs(v) < 1e-12) return x > a && x < c;
            double s = (a - x) / v, t = (c - x) / v; if (s > t) (s, t) = (t, s); lo = Math.Max(lo, s); hi = Math.Min(hi, t); return lo < hi;
        }
        return Slab(p[0], d[0], b.X0, b.X1) && Slab(p[1], d[1], b.Y0, b.Y1) && Slab(p[2], d[2], b.Z0, b.Z1);
    }
}
