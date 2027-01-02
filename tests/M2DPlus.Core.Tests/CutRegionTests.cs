using M2DPlus.Core.Experimental.IntervalVisibility;
using Xunit;
using Shapes = M2DPlus.Core.Tests.SurfaceMeshingTests;

namespace M2DPlus.Core.Tests;

public sealed partial class KeptDrawingTests
{
    private static CutRegion[] Regions(ObjectShape shape, Affine place, DrawnView view) => KeptDrawing.Draw([new(shape, place)], view, null, 1).Objects[0].InView?.Regions ?? [];

    /// <summary>The triangles of the lid, clipped one by one.</summary>
    private static double Material(ObjectShape shape, Affine place, DrawnView view)
    {
        double sum = 0;
        foreach (var t in KeptDrawing.Draw([new(shape, place)], view, null, 1).Objects[0].InView?.Triangles ?? [])
        {
            if (t.Face != shape.Faces.Length) continue;
            List<(double X, double Y)> p = [(t.A.X, t.A.Y), (t.B.X, t.B.Y), (t.C.X, t.C.Y)];
            foreach (var (a, b, c) in new[] { (1, 0, view.X0), (-1, 0, -view.X1), (0, 1, view.Y0), (0, -1, -view.Y1) })
            {
                var q = new List<(double X, double Y)>();
                for (var i = 0; i < p.Count; i++)
                {
                    var (from, to) = (p[i], p[(i + 1) % p.Count]); double h = a * from.X + b * from.Y - c, g = a * to.X + b * to.Y - c;
                    if (h >= 0) q.Add(from);
                    if (h >= 0 != g >= 0) q.Add((from.X + h / (h - g) * (to.X - from.X), from.Y + h / (h - g) * (to.Y - from.Y)));
                }
                p = q;
            }
            for (var i = 2; i < p.Count; i++) sum += Math.Abs((p[i - 1].X - p[0].X) * (p[i].Y - p[0].Y) - (p[i].X - p[0].X) * (p[i - 1].Y - p[0].Y)) / 2;
        }
        return sum;
    }

    private static double Around(CutLoop l) { var p = l.Points; double sum = 0; for (int i = p.Length - 2, j = 0; j < p.Length; i = j, j += 2) sum += Math.Sqrt((p[j] - p[i]) * (p[j] - p[i]) + (p[j + 1] - p[i + 1]) * (p[j + 1] - p[i + 1])); return sum; }

    [Theory, MemberData(nameof(Seeds))]
    public void ACropKeepsTheMaterialWithinIt(int seed)
    {
        var random = new Random(seed); var cut = 0;
        double Anywhere(double size) => random.Next(3) == 0 ? Math.Round(random.NextDouble() * 10 - 5) * size / 10 : (random.NextDouble() - .5) * size; // often on a side or a corner
        for (var run = 0; run < 400; run++)
        {
            double x = Anywhere(1400), y = Anywhere(1400); var crop = Plan with { Cut = 10, X0 = x, Y0 = y, X1 = x + 50 + random.NextDouble() * 900, Y1 = y + 50 + random.NextDouble() * 900 };
            var shape = Kinds[random.Next(Kinds.Length)]; var place = At(Anywhere(1000), Anywhere(1000), random.Next(2) * -40, random.Next(4) * Math.PI / 8, random.Next(2) == 0);
            var regions = Regions(shape, place, crop); Assert.Equal(Material(shape, place, crop), regions.Where(r => r.Area > 0).Sum(r => r.Loops.Sum(Area)), 5d); cut += regions.Length; // what ends just beyond the crop ends at it
            foreach (var region in regions.Where(_ => shape.Closed))
            {
                // The area is that inside the curves. They are at most a tenth of the mesh tolerance beside the sides.
                Assert.Equal(region.Area, region.Loops.Sum(Area), 1e-6 + crop.Mesh / 10 * region.Loops.Sum(Around)); Assert.True(Area(region.Loops[0]) > 0); Assert.All(region.Loops[1..], l => Assert.True(Area(l) < 0));
                foreach (var l in region.Loops)
                    for (int i = 0, k = l.Faces.Length - 1; i < l.Faces.Length; k = i++)
                    {
                        double x0 = l.Points[2 * k], y0 = l.Points[2 * k + 1], x1 = l.Points[2 * i], y1 = l.Points[2 * i + 1]; bool On(double a, double b, double at) => Math.Abs(a - at) < 1e-6 && Math.Abs(b - at) < 1e-6;
                        Assert.InRange(x1, crop.X0 - 1e-6, crop.X1 + 1e-6); Assert.InRange(y1, crop.Y0 - 1e-6, crop.Y1 + 1e-6);
                        if (l.Faces[k] < 0) Assert.True(On(x0, x1, crop.X0) || On(x0, x1, crop.X1) || On(y0, y1, crop.Y0) || On(y0, y1, crop.Y1));
                    }
            }
        }
        Assert.True(cut > 50);
    }

    [Fact]
    public void RegionsHaveTheirHoles()
    {
        var plate = Assert.Single(Regions(Kinds[8], At(0, 0, 995), Plan)); Assert.Equal(101, plate.Loops.Length); Assert.DoesNotContain(-1, plate.Loops.SelectMany(l => l.Faces));
        Assert.Equal(1e6 - 100 * Math.PI * 400, plate.Area, 100 * 100d);
        // A crop through the middle of a row of ten holes opens them, and leaves a comb.
        var half = Assert.Single(Regions(Kinds[8], At(0, 0, 995), Plan with { X0 = 0, Y0 = 0, X1 = 1000, Y1 = 50 })); Assert.Single(half.Loops); Assert.Equal(11, half.Loops[0].Faces.Count(f => f < 0));
        // One that is narrower than a column of holes leaves what is between them.
        var pieces = Regions(Kinds[8], At(0, 0, 995), Plan with { X0 = 45, X1 = 55 }); Assert.Equal(11, pieces.Length); Assert.All(pieces, p => Assert.Single(p.Loops));
        // All of a small crop is material.
        var inside = Assert.Single(Regions(Kinds[1], At(0, 0, 0), Plan with { X0 = 100, Y0 = 20, X1 = 300, Y1 = 60 })); Assert.Equal(200 * 40, inside.Area, 1e-9); Assert.All(Assert.Single(inside.Loops).Faces, f => Assert.Equal(-1, f));
        Assert.Empty(Regions(Kinds[1], At(0, 0, 0), Plan with { X0 = 100, Y0 = 120, X1 = 300, Y1 = 160 }));
        // A sheet is a line, and ends where the crop does.
        var sheet = Assert.Single(Regions(Kinds[9], At(0, 0, 500), Plan with { X0 = 100, Y0 = -100, X1 = 200, Y1 = 900 })); Assert.Equal(0, sheet.Area); var line = Assert.Single(sheet.Loops); Assert.False(line.Closed);
        Assert.Equal([100, 40, 200, 80], line.Points.Select(v => Math.Round(v, 6)));
    }

    /// <summary>A wall that ends at the crop is not cropped, even when it ends a little beyond.</summary>
    [Theory, InlineData(0), InlineData(.05), InlineData(-.05), InlineData(.2)]
    public void WhatEndsAtTheCropHasItsOwnBorder(double beyond)
    {
        var wall = Assert.Single(Regions(Kinds[1], At(0, 0, 0), Plan with { X0 = -500, Y0 = -500, X1 = 1000 - beyond, Y1 = 500 })); var loop = Assert.Single(wall.Loops);
        Assert.Equal(beyond > .1 ? 1 : 0, loop.Faces.Count(f => f < 0)); Assert.Equal(1000 - Math.Max(0, beyond), Enumerable.Range(0, loop.Faces.Length).Max(i => loop.Points[2 * i]), 1e-9);
    }

    /// <summary>A pipe that is cut along its length: each side runs through many triangles and is one line.</summary>
    [Fact]
    public void AStraightCutHasNoPointsBetweenItsEnds()
    {
        var lying = new Affine(0, 0, 1, 0, 1, 0, 0, 0, 0, 1, 0, 0); var pipe = Shape(Shapes.Cylinder(90, 700).Body, .01);
        Assert.Equal(4, Assert.Single(Regions(pipe, lying, Plan with { Cut = 30, Mesh = .01 })).Loops[0].Faces.Length);
    }

    [Fact]
    public void ShortEdgesAreCounted()
    {
        Assert.Equal(0, KeptDrawing.Draw([new(Kinds[0], Affine.Identity)], Top, null, 1).Objects[0].InView!.ShortEdges);
        Assert.Equal(4, KeptDrawing.Draw([new(Kinds[0], Affine.Identity)], Top with { Tolerance = 100 }, null, 1).Objects[0].InView!.ShortEdges); // 200 long
    }
}
