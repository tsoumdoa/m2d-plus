using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.SurfaceMeshing;
using M2DPlus.Core.Placement;
using Xunit;
using static M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer;

namespace M2DPlus.Core.Tests;

// The outlines of round faces against what is truly in front of them. A facet beside an outline is steep and reaches a little over it,
// so this is where a face most easily hides its own line, or lets one far below it show.
public sealed partial class SurfaceMeshingTests
{
    /// <summary>Mesh, line and the accuracy of an outline, as a drawing at 0.1 mm has them.</summary>
    private const double OutlineError = Tolerance + .01 + .1;

    private static Triangle[] Seen(BodyData body, Func<Vector3, Vector3> turn)
    {
        var mesh = BodyMesher.Mesh([body], Tolerance, new()).Single(); Assert.Null(mesh.Failure);
        var (p, t) = mesh.Faces.Single(); Vertex Corner(int i) { var at = turn(new(p[3 * t[i]], p[3 * t[i] + 1], p[3 * t[i] + 2])); return new(at.X, at.Y, at.Z); }
        return [.. Enumerable.Range(0, t.Length / 3).Select(i => new Triangle(Corner(3 * i), Corner(3 * i + 1), Corner(3 * i + 2), 0))];
    }

    /// <summary>A sheet of straight runs and round bends as one cubic, with a full knot at each joint. Most runs are almost vertical.</summary>
    private static (double X, double Z)[] Bent(Random random, out double[] knots)
    {
        double F(double a, double b) => a + random.NextDouble() * (b - a);
        double Heading() => random.Next(10) < 7 ? (random.Next(2) * 180 - 90) + F(-1, 1) * (random.Next(2) == 0 ? .3 : 3) : F(-180, 180);
        List<(double X, double Z)> line = [(0, 0)]; List<double> at = [0]; double size = Math.Pow(10, F(-1, .5)), now = Heading();
        void Piece(double from, double to, double x, double z, double hand, double length)
        {
            var (x0, z0) = line[^1]; (double s0, double c0) = Math.SinCos(from * Math.PI / 180); (double s1, double c1) = Math.SinCos(to * Math.PI / 180);
            line.AddRange([(x0 + hand * c0, z0 + hand * s0), (x0 + x - hand * c1, z0 + z - hand * s1), (x0 + x, z0 + z)]); at.Add(at[^1] + length);
        }
        void Run() { var l = size * Math.Pow(10, F(0, 3)); var (s, c) = Math.SinCos(now * Math.PI / 180); Piece(now, now, l * c, l * s, l / 3, l); }
        Run();
        for (var bends = random.Next(1, 8); bends > 0; bends--)
        {
            double turn = Math.IEEERemainder(Heading() - now, 360), radius = size * Math.Pow(10, F(0, 1.7)); if (Math.Abs(turn) < 5) turn += 180;
            var parts = (int)Math.Ceiling(Math.Abs(turn) / 80);
            for (var k = 0; k < parts; k++, now += turn / parts)
            {
                double to = now + turn / parts, side = Math.Sign(turn) * radius, step = Math.Abs(turn) / parts * Math.PI / 180;
                var (s0, c0) = Math.SinCos(now * Math.PI / 180); var (s1, c1) = Math.SinCos(to * Math.PI / 180);
                Piece(now, to, side * (s1 - s0), side * (c0 - c1), 4 / 3d * Math.Tan(step / 4) * radius, radius * step);
            }
            Run();
        }
        knots = [.. at.SelectMany(k => new[] { k, k, k })]; return [.. line];
    }

    /// <summary>Level, and rising along its length. That moves no outline and nothing in front of it, but each facet then reaches far above and below the line.</summary>
    [Theory] [InlineData(1, 0)] [InlineData(6, -60)] [InlineData(7, 300)]
    public void OutlinesOfBentSheetsAgreeWithTheTrueSheet(int seed, double rise)
    {
        var random = new Random(seed); int shown = 0, hidden = 0;
        for (var i = 0; i < 400; i++)
        {
            var line = Bent(random, out var knots); var body = Patch(Extruded(3, knots, line)); Triangle[]? mesh = null;
            (double X, double Z)[] true_ = [line[0], .. Enumerable.Range(0, line.Length / 3).SelectMany(p => Enumerable.Range(1, 300).Select(k => On(p, k / 300d)))];
            (double, double) On(int p, double t)
            {
                double u = 1 - t, a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t; var q = line.AsSpan(3 * p, 4);
                return (a * q[0].X + b * q[1].X + c * q[2].X + d * q[3].X, a * q[0].Z + b * q[1].Z + c * q[2].Z + d * q[3].Z);
            }
            for (var k = 1; k < true_.Length - 1; k++)
            {
                var (x, z) = true_[k]; if (!((x - true_[k - 1].X) * (true_[k + 1].X - x) < 0)) continue;
                // Another part of the sheet that comes this near cannot be told from the part with the outline.
                int from = k, to = k; bool Near(int j) => Hypot(true_[j].X - x, true_[j].Z - z) < .5; while (from > 0 && Near(from - 1)) from--; while (to < true_.Length - 1 && Near(to + 1)) to++;
                if (Enumerable.Range(0, true_.Length).Any(j => (j < from || j > to) && Near(j))) continue;
                double Front(double at)
                {
                    var top = double.MinValue;
                    for (var j = 1; j < true_.Length; j++) if (true_[j - 1].X <= at != true_[j].X <= at) top = Math.Max(top, true_[j - 1].Z + (true_[j].Z - true_[j - 1].Z) * (at - true_[j - 1].X) / (true_[j].X - true_[j - 1].X));
                    return top - z;
                }
                double[] steps = [.01, .1, .2, .3, .45], left = [.. steps.Select(s => Front(x - s))], right = [.. steps.Select(s => Front(x + s))];
                bool free = left.All(f => f <= 0) || right.All(f => f <= 0), covered = left.Concat(right).All(f => f > .5); if (!free && !covered) continue;
                var piece = Assert.Single(IntervalEngine.Solve(mesh ??= Seen(body, p => new(p.X, p.Y, p.Z + p.Y / 100 * rise)), [new([x, 10, z + .1 * rise, x, 90, z + .9 * rise], 0, -1, OutlineError, true)], Tolerance, 1).Pieces);
                Assert.True(piece.Visible == free, $"sheet {i}, outline at {x:F3}, {z:F3}: {(free ? "nothing is in front" : "covered on both sides")}"); if (free) shown++; else hidden++;
            }
        }
        Assert.True(shown > 300 && hidden > 150, $"{shown} seen, {hidden} hidden");
    }

    [Theory] [InlineData(330, 110, .3)] [InlineData(330, 110, 1)] [InlineData(330, 110, 20)] [InlineData(60, 5, 2)] [InlineData(60, 5, 70)] [InlineData(700, 40, 5)]
    public void ARingShowsItsWholeOutline(double big, double r, double tilt)
    {
        // Seen along z after turning it about x. Nothing of the ring is in front of either outline while the hole is open.
        var (s, c) = Math.SinCos(tilt * Math.PI / 180); Vector3 Turn(Vector3 p) => new(p.X, p.Y * c - p.Z * s, p.Y * s + p.Z * c);
        IntervalLine Outline(int side) => new([.. Enumerable.Range(0, 2001).SelectMany(i =>
        {
            var (sin, cos) = Math.SinCos(2 * Math.PI * i / 2000); double up = Math.Atan(-sin * s / c), out_ = big + side * r * Math.Cos(up); var p = Turn(new(out_ * cos, out_ * sin, side * r * Math.Sin(up))); return new[] { p.X, p.Y, p.Z };
        })], 0, -1, OutlineError, true);
        Assert.Equal([new(0, 0, 1, true), new(1, 0, 1, true)], IntervalEngine.Solve(Seen(Torus(big, r).Body, Turn), [Outline(1), Outline(-1)], Tolerance, 1).Pieces);
    }
}
