using M2DPlus.Core.Experimental.SurfaceMeshing;
using Xunit;
using Spot = (double X, double Y);

namespace M2DPlus.Core.Tests;

public sealed class PlaneMeshTests
{
    [Fact]
    public void RandomLoopsMatchBruteForce()
    {
        var random = new Random(1);
        for (var round = 0; round < 400; round++)
        {
            // Every other round uses few whole numbers: corners repeat, sides touch, overlap and cross all the time.
            var whole = round % 2 == 0;
            var loops = new Spot[random.Next(1, 4)][];
            for (var i = 0; i < loops.Length; i++)
                loops[i] = [.. Enumerable.Range(0, random.Next(1, 9)).Select(_ =>
                    whole ? ((double)random.Next(6), (double)random.Next(6)) : (random.NextDouble() * 6, random.NextDouble() * 6))];
            var mesh = Built(loops);
            Check(mesh, loops, $"round {round}, no points");
            for (var i = 0; i < 12; i++)
            {
                double x = whole ? random.Next(13) / 2.0 : random.NextDouble() * 6, y = whole ? random.Next(13) / 2.0 : random.NextDouble() * 6;
                var before = mesh.PointCount;
                var index = mesh.Add(x, y);
                Assert.Equal(index < 0 ? before : before + 1, mesh.PointCount);
                if (index >= 0) Assert.Equal(before, index);
            }
            Check(mesh, loops, $"round {round}, with points");
        }
    }

    [Fact]
    public void ShapesThatAreOrdinaryInModels()
    {
        Spot[] square = [(0, 0), (8, 0), (8, 8), (0, 8)];
        // Nested holes, whatever their direction or order.
        Spot[][] nested = [Box(3, 3, 5, 5), square, [.. Enumerable.Reverse(Box(1, 1, 7, 7))], Box(2, 2, 6, 6)];
        Assert.Equal(64 - 36 + 16 - 4, Area(Check(Built(nested), nested, "nested")), 6);
        // The same loop twice encloses nothing.
        Assert.Empty(Built(square, square).Triangles());
        // A bridge to a hole, walked there and back.
        Spot[][] bridge = [[(0, 0), (8, 0), (8, 8), (0, 8), (0, 0), (3, 3), (3, 5), (5, 5), (5, 3), (3, 3)]];
        Assert.Equal(60, Area(Check(Built(bridge), bridge, "bridge")), 6);
        // A slit that ends inside.
        Spot[][] slit = [[(0, 0), (4, 0), (4, 5), (4, 0), (8, 0), (8, 8), (0, 8)]];
        Assert.Equal(64, Area(Check(Built(slit), slit, "slit")), 6);
        // Loops that touch in a corner, along a side, and in the middle of a side.
        Spot[][] touching = [square, Box(8, 8, 9, 9), Box(8, 2, 10, 4), [(4, 0), (6, 2), (2, 2)]];
        Assert.Equal(64 + 1 + 4 - 4, Area(Check(Built(touching), touching, "touching")), 6);
        // Two squares that cross: the common part is enclosed twice. The four points are where the sides cross.
        Spot[][] crossing = [square, Box(4, 4, 12, 12)];
        var crossed = Built(crossing);
        Assert.Equal(64 + 64 - 32, Area(Check(crossed, crossing, "crossing")), 6);
        Assert.Equal(10, crossed.PointCount);
        Assert.Equal(new Spot[] { (4, 8), (8, 4) }, new[] { crossed.Point(8), crossed.Point(9) }.Order());
        // Repeated corners and corners on a straight line.
        Spot[][] repeated = [[(0, 0), (0, 0), (2, 0), (4, 0), (4, 0), (8, 0), (8, 8), (0, 8), (0, 4), (0, 0)]];
        Assert.Equal(64, Area(Check(Built(repeated), repeated, "repeated")), 6);
    }

    [Fact]
    public void StarsThatCrossThemselves()
    {
        foreach (var (corners, turns) in new[] { (5, 2), (8, 3), (12, 5), (31, 14) })
        {
            Spot[][] star = [[.. Enumerable.Range(0, corners).Select(i => OnCircle(i * turns / (double)corners, 10))]];
            Check(Built(star), star, $"star {corners}/{turns}");
        }
        Spot[][] rough = [[.. Enumerable.Range(0, 60).Select(i => OnCircle(i / 60.0, i % 2 == 0 ? 10 : .5))]];
        Check(Built(rough), rough, "star with long arms");
    }

    [Fact]
    public void PlateWithAHundredHoles()
    {
        var loops = new List<Spot[]> { Box(0, 0, 100, 100) };
        for (var i = 0; i < 100; i++)
        {
            double x = i % 10 * 10 + 5, y = i / 10 * 10 + 5;
            loops.Add([.. Enumerable.Range(0, 12).Select(k => OnCircle(k / 12.0, 4)).Select(p => (p.X + x, p.Y + y))]);
        }
        var mesh = Built([.. loops]);
        Assert.Equal(10000 - 100 * 12 * 8 * Math.Sin(Math.PI / 6), Area(Check(mesh, [.. loops], "plate", circles: false)), 2);
        Refine(mesh, .5);
        Assert.Equal(10000 - 100 * 12 * 8 * Math.Sin(Math.PI / 6), Area(Check(mesh, [.. loops], "fine plate", circles: false)), 2);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-3e7, 2e9)]
    [InlineData(1e14, -1e14)]
    public void ThinStripsNearAndFar(double x, double y)
    {
        // At 1e14 numbers are 1/64 apart, so that strip is wider.
        var wide = Math.Abs(x) > 1e12 ? 1 : .01;
        Spot[][] strip = [[.. Enumerable.Range(0, 1001).Select(i => (x + i, y)), .. Enumerable.Range(0, 334).Select(i => (x + 1000 - 3 * i, y + wide))]];
        var mesh = Built(strip);
        foreach (var i in Enumerable.Range(1, 900)) mesh.Add(x + i, y + wide / 2);
        Check(mesh, [.. strip.Select(l => l.Select(p => (p.X - x, p.Y - y)).ToArray())], "strip", circles: false, x, y);
        Assert.Equal(wide * (1000 + 999) / 2, Area(Spots(mesh, x, y)), 2);
    }

    [Fact]
    public void ManyPointsOnOneLineOrCircle()
    {
        Spot[][] round = [[.. Enumerable.Range(0, 64).Select(i => OnCircle(i / 64.0, 20))]];
        var mesh = Built(round);
        for (var i = 1; i < 40; i++) Assert.True(mesh.Add(i - 20, 0) >= 0);
        for (var i = 0; i < 48; i++) mesh.Add(OnCircle(i / 48.0, 10).X, OnCircle(i / 48.0, 10).Y);
        Check(mesh, round, "circle");

        // On a whole grid every four neighbours share a circle.
        Spot[][] square = [Box(0, 0, 12, 12)];
        mesh = Built(square);
        for (var i = 0; i < 169; i++) mesh.Add(i * 5 % 13, i * 5 / 13 % 13);
        Assert.Equal(4 + 121, mesh.PointCount);
        Check(mesh, square, "grid");

        // All corners on one line but one.
        Spot[][] line = [[.. Enumerable.Range(0, 200).Select(i => ((double)(i * 77 % 200), 0.0)), (100, 50)]];
        Check(Built(line), line, "line", circles: false);
    }

    [Fact]
    public void TakesEveryFinalTriangleAndNoneThatWasReplaced()
    {
        var random = new Random(5);
        for (var round = 0; round < 60; round++)
        {
            Spot[] loop = [.. Enumerable.Range(0, 12).Select(i => OnCircle(i / 12.0, 3 + 4 * random.NextDouble()))];
            var mesh = Built(loop);
            var taken = new HashSet<(int, int, int)>();
            for (var step = 0; step < 150; step++)
            {
                if (random.Next(3) == 0) { mesh.Add(random.NextDouble() * 12 - 6, random.NextDouble() * 12 - 6); continue; }
                if (!mesh.TryTake(out var a, out var b, out var c)) continue;
                Assert.Contains(Turned(a, b, c), Corners(mesh));
                taken.Add(Turned(a, b, c));
            }
            while (mesh.TryTake(out var a, out var b, out var c))
            {
                Assert.Contains(Turned(a, b, c), Corners(mesh));
                taken.Add(Turned(a, b, c));
            }
            Assert.Subset(taken, Corners(mesh));
            Assert.False(mesh.TryTake(out _, out _, out _));
        }
        // Without adding, each comes once.
        var plain = Built(Box(0, 0, 5, 5), Box(1, 1, 2, 2));
        var count = 0;
        while (plain.TryTake(out _, out _, out _)) count++;
        Assert.Equal(plain.Triangles().Length / 3, count);
    }

    [Fact]
    public void BuiltAgainIsTheSameAsFresh()
    {
        var random = new Random(9);
        var used = new PlaneMesh();
        for (var round = 0; round < 150; round++)
        {
            var size = round % 3 == 0 ? 90 : 9;
            Spot[][] loops = [[.. Enumerable.Range(0, size).Select(i => OnCircle(i / (double)size, 2 + 7 * random.NextDouble()))], Box(-1, -3, 4, 1)];
            var fresh = Built(loops);
            // A build that fails, or a mesh left half taken, leaves nothing behind.
            if (round % 5 == 0) Assert.False(used.Build([0, 0, 1, 0, double.NaN, 1], [0, 3]));
            Assert.True(Build(used, loops));
            if (round % 2 == 0) { Refine(fresh, 1); Refine(used, 1); }
            Assert.Equal(fresh.Triangles(), used.Triangles());
            Assert.Equal(fresh.PointCount, used.PointCount);
            for (var i = 0; i < fresh.PointCount; i++) Assert.Equal(fresh.Point(i), used.Point(i));
            used.TryTake(out _, out _, out _);
        }
    }

    [Fact]
    public void NothingToFillIsNotAFailure()
    {
        Spot[][][] empty = [[], [[]], [[(3, 4)]], [[(3.3, 4.4), (3.3, 4.4), (3.3, 4.4)]], [[(0, 0), (5, 5)]], [[(0, 0), (5, 5), (2, 2)]], [[(0, 0), (0, 0)], []]];
        foreach (var loops in empty)
        {
            var mesh = Built(loops);
            Assert.Empty(mesh.Triangles());
            Assert.False(mesh.TryTake(out _, out _, out _));
            Assert.Equal(-1, mesh.Add(1, 1));
            Assert.Equal(loops.Sum(l => l.Length), mesh.PointCount);
            var corners = loops.SelectMany(l => l).ToArray();
            for (var i = 0; i < corners.Length; i++)
            {
                Assert.Equal(corners[i].X, mesh.Point(i).X, 1e-7);
                Assert.Equal(corners[i].Y, mesh.Point(i).Y, 1e-7);
            }
        }
    }

    [Fact]
    public void WhatItCannotDoIsAFailureWithAReason()
    {
        var mesh = new PlaneMesh();
        void Fails(double[] points, int[] loops)
        {
            Assert.False(mesh.Build(points, loops));
            Assert.False(string.IsNullOrEmpty(mesh.Failure));
            Assert.Equal(0, mesh.PointCount);
            Assert.Empty(mesh.Triangles());
            Assert.Equal(-1, mesh.Add(.5, .5));
            Assert.False(mesh.TryTake(out _, out _, out _));
        }
        Fails([0, 0, 1, 0, double.NaN, 1], [0, 3]);
        Fails([0, 0, 1, 0, double.PositiveInfinity, 1], [0, 3]);
        Fails([-1.7e308, 0, 1.7e308, 0, 0, 1], [0, 3]);
        // Far away for their size: no grid can hold them.
        Fails([0, 1e308, 1, 1e308, 2, 1e308], [0, 3]);
        Fails([1e300, 0, 1e300, 1, 1e300, 2], [0, 3]);
        Fails([0, 0, 1, 0, 1], [0, 2]);
        Fails([0, 0, 1, 0, 1, 1], [0, 4]);
        Fails([0, 0, 1, 0, 1, 1], [0, 3, 2]);
        Fails([0, 0, 1, 0, 1, 1], [int.MaxValue, int.MaxValue]);
        // A thousand sides across each other make far more crossings than any face has.
        var random = new Random(3);
        Fails([.. Enumerable.Range(0, 4000).Select(_ => random.NextDouble())], [0, 2000]);
        Assert.True(mesh.Build([0, 0, 1, 0, 1, 1], [0, 3]));
        Assert.Null(mesh.Failure);
        foreach (var bad in new[] { double.NaN, double.PositiveInfinity, 1e300, -5 }) Assert.Equal(-1, mesh.Add(bad, .5));
        Assert.Equal(-1, mesh.Add(.5, 0));
        Assert.Equal(-1, mesh.Add(1, 1));
        Assert.Equal(3, mesh.Add(.6, .3));
        Assert.Equal(-1, mesh.Add(.6, .3));
    }

    [Theory]
    [InlineData(1e-250)]
    [InlineData(1e-12)]
    [InlineData(1e200)]
    public void AnySizeWorks(double size)
    {
        var mesh = new PlaneMesh();
        Assert.True(mesh.Build([0, 0, size, 0, size, size, 0, size], [0, 4]));
        Assert.Equal(4, mesh.Add(size / 2, size / 2));
        Assert.Equal(12, mesh.Triangles().Length);
        Assert.Equal(.5, mesh.Point(4).X / size, 1e-8);
        Assert.Equal(.5, mesh.Point(4).Y / size, 1e-8);
    }

    private static Spot OnCircle(double turn, double radius) => (radius * Math.Cos(2 * Math.PI * turn), radius * Math.Sin(2 * Math.PI * turn));
    private static Spot[] Box(double x0, double y0, double x1, double y1) => [(x0, y0), (x1, y0), (x1, y1), (x0, y1)];

    private static bool Build(PlaneMesh mesh, Spot[][] loops)
    {
        var starts = new List<int>();
        var points = new List<double>();
        foreach (var loop in loops)
        {
            starts.AddRange([points.Count / 2, loop.Length]);
            foreach (var (x, y) in loop) points.AddRange([x, y]);
        }
        return mesh.Build([.. points], [.. starts]);
    }

    private static PlaneMesh Built(params Spot[][] loops)
    {
        var mesh = new PlaneMesh();
        Assert.True(Build(mesh, loops), mesh.Failure);
        return mesh;
    }

    private static void Refine(PlaneMesh mesh, double area)
    {
        while (mesh.TryTake(out var a, out var b, out var c))
        {
            Spot p = mesh.Point(a), q = mesh.Point(b), r = mesh.Point(c);
            if (Cross(p, q, r) > 2 * area) mesh.Add((p.X + q.X + r.X) / 3, (p.Y + q.Y + r.Y) / 3);
        }
    }

    private static (int, int, int) Turned(int a, int b, int c) => a < b && a < c ? (a, b, c) : b < c ? (b, c, a) : (c, a, b);

    private static HashSet<(int, int, int)> Corners(PlaneMesh mesh) => [.. mesh.Triangles().Chunk(3).Select(t => Turned(t[0], t[1], t[2]))];

    private static Spot[] Spots(PlaneMesh mesh, double x = 0, double y = 0) =>
        [.. mesh.Triangles().Select(mesh.Point).Select(p => (p.X - x, p.Y - y))];

    private static double Cross(Spot a, Spot b, Spot c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
    private static double Area(Spot[] corners) => corners.Chunk(3).Sum(t => Cross(t[0], t[1], t[2])) / 2;

    /// <summary>Everything that must hold, worked out without the mesh's own structure. Returns the corners of the triangles.</summary>
    private static Spot[] Check(PlaneMesh mesh, Spot[][] loops, string what, bool circles = true, double x = 0, double y = 0)
    {
        const double near = 1e-6;
        var triangles = mesh.Triangles();
        var points = Enumerable.Range(0, mesh.PointCount).Select(mesh.Point).Select(p => (X: p.X - x, Y: p.Y - y)).ToArray();
        (Spot A, Spot B)[] sides = [.. loops.SelectMany(l => l.Select((p, i) => (p, l[(i + 1) % l.Length]))).Where(s => s.Item1 != s.Item2)];

        // Right area, all anticlockwise, and no side used twice in one direction: then nothing overlaps.
        var directed = new HashSet<(int, int)>();
        foreach (var t in triangles.Chunk(3))
        {
            Assert.True(Cross(points[t[0]], points[t[1]], points[t[2]]) > 0, what);
            for (var i = 0; i < 3; i++) Assert.True(directed.Add((t[i], t[(i + 1) % 3])), what);
        }
        // Rounding moves a side by one step of the grid at most.
        var corners = loops.SelectMany(l => l).ToArray();
        var step = corners.Length == 0 ? 0 : Math.Max(corners.Max(p => p.X) - corners.Min(p => p.X), corners.Max(p => p.Y) - corners.Min(p => p.Y)) / (1 << 29);
        var around = sides.Sum(s => Math.Abs(s.B.X - s.A.X) + Math.Abs(s.B.Y - s.A.Y));
        Assert.Equal(OddEvenArea(sides), Area([.. triangles.Select(i => points[i])]), step * around + 1e-9);

        // A triangle side without a neighbour lies on a loop.
        foreach (var (a, b) in directed)
            if (!directed.Contains((b, a)))
                Assert.True(sides.Any(s => Distance(s, points[a]) < near && Distance(s, points[b]) < near), what + ": open side");

        // Between two neighbouring points on a loop side there is a triangle side, unless both sides of it are outside.
        foreach (var side in sides)
        {
            double dx = side.B.X - side.A.X, dy = side.B.Y - side.A.Y, length = Math.Sqrt(dx * dx + dy * dy);
            var used = triangles.ToHashSet();
            int[] chain = [.. Enumerable.Range(0, points.Length).Where(i => used.Contains(i) && Distance(side, points[i]) < near)
                .OrderBy(i => (points[i].X - side.A.X) * dx + (points[i].Y - side.A.Y) * dy)];
            for (var i = 1; i < chain.Length; i++)
            {
                Spot a = points[chain[i - 1]], b = points[chain[i]], middle = ((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                // Where more than two sides cross in one place, or a point was added on a crossed side, rounding can leave a few points
                // a step or two apart. They count as one.
                if (Near(a, b) || chain.Any(k => Near(points[k], a) && chain.Any(m => Near(points[m], b) && (directed.Contains((k, m)) || directed.Contains((m, k)))))) continue;
                double offX = -dy / length * 1e-5, offY = dx / length * 1e-5;
                Assert.False(IsInside(sides, (middle.X + offX, middle.Y + offY)) || IsInside(sides, (middle.X - offX, middle.Y - offY)), what + ": lost side");
            }
        }
        static bool Near(Spot a, Spot b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) < near;
        if (!circles) return [.. triangles.Select(i => points[i])];

        // No point inside the circle of a triangle can be seen from the middle of that triangle. A crossing is rounded, so a point on
        // such a side may leave a triangle as flat as the rounding, whose circle means nothing,
        // and a point added there may be on either side of it.
        var given = loops.Sum(l => l.Length);
        foreach (var t in triangles.Chunk(3))
        {
            Spot a = points[t[0]], b = points[t[1]], c = points[t[2]], middle = ((a.X + b.X + c.X) / 3, (a.Y + b.Y + c.Y) / 3);
            if (Cross(a, b, c) < near) continue;
            for (var i = 0; i < points.Length; i++)
                if (InCircle(a, b, c, points[i]) > near && !(i >= given && sides.Any(s => Distance(s, points[i]) < near)))
                    Assert.True(sides.Any(s => Blocks(s, middle, points[i])), what + ": a point in a circle");
        }
        return [.. triangles.Select(i => points[i])];
    }

    private static double Distance((Spot A, Spot B) side, Spot p)
    {
        double dx = side.B.X - side.A.X, dy = side.B.Y - side.A.Y;
        var t = Math.Clamp(((p.X - side.A.X) * dx + (p.Y - side.A.Y) * dy) / (dx * dx + dy * dy), 0, 1);
        return Math.Sqrt(Math.Pow(side.A.X + t * dx - p.X, 2) + Math.Pow(side.A.Y + t * dy - p.Y, 2));
    }

    /// <summary>The side cuts the view from the eye to the point, before it gets there.</summary>
    private static bool Blocks((Spot A, Spot B) side, Spot eye, Spot point)
    {
        if (Distance(side, point) < 1e-7) return false;
        double a = Cross(eye, point, side.A), b = Cross(eye, point, side.B), c = Cross(side.A, side.B, eye), d = Cross(side.A, side.B, point);
        return Math.Min(a, b) <= 1e-9 && Math.Max(a, b) >= -1e-9 && Math.Min(c, d) <= 1e-9 && Math.Max(c, d) >= -1e-9;
    }

    private static double InCircle(Spot a, Spot b, Spot c, Spot d)
    {
        double ax = a.X - d.X, ay = a.Y - d.Y, bx = b.X - d.X, by = b.Y - d.Y, cx = c.X - d.X, cy = c.Y - d.Y;
        return (ax * ax + ay * ay) * (bx * cy - by * cx) - (bx * bx + by * by) * (ax * cy - ay * cx) + (cx * cx + cy * cy) * (ax * by - ay * bx);
    }

    private static bool IsInside((Spot A, Spot B)[] sides, Spot p) =>
        sides.Count(s => s.A.Y > p.Y != s.B.Y > p.Y && s.A.X + (p.Y - s.A.Y) / (s.B.Y - s.A.Y) * (s.B.X - s.A.X) > p.X) % 2 == 1;

    /// <summary>Cuts the plane into rows at every corner and crossing. In a row, the sides in order bound inside and outside in turn.</summary>
    private static double OddEvenArea((Spot A, Spot B)[] sides)
    {
        var rows = new SortedSet<double>(sides.SelectMany(s => new[] { s.A.Y, s.B.Y }));
        for (var i = 0; i < sides.Length; i++)
            for (var j = 0; j < i; j++)
            {
                double c = Cross(sides[j].A, sides[j].B, sides[i].A), d = Cross(sides[j].A, sides[j].B, sides[i].B);
                double e = Cross(sides[i].A, sides[i].B, sides[j].A), f = Cross(sides[i].A, sides[i].B, sides[j].B);
                if (c > 0 != d > 0 && e > 0 != f > 0) rows.Add(sides[i].A.Y + c / (c - d) * (sides[i].B.Y - sides[i].A.Y));
            }
        var area = 0.0;
        foreach (var (low, high) in rows.Zip(rows.Skip(1)))
        {
            var middle = (low + high) / 2;
            double[] cuts = [.. sides.Where(s => s.A.Y > middle != s.B.Y > middle)
                .Select(s => s.A.X + (middle - s.A.Y) / (s.B.Y - s.A.Y) * (s.B.X - s.A.X)).Order()];
            for (var i = 1; i < cuts.Length; i += 2) area += (cuts[i] - cuts[i - 1]) * (high - low);
        }
        return area;
    }
}
