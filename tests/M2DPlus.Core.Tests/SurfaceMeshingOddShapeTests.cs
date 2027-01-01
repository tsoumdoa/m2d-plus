using M2DPlus.Core.Experimental.SurfaceMeshing;
using M2DPlus.Core.Placement;
using Xunit;

namespace M2DPlus.Core.Tests;

/// <summary>Shapes that no real model has. Each must come out right or be refused.</summary>
public sealed partial class SurfaceMeshingTests
{
    private static readonly Dictionary<string, Func<BodyData>> Odd = new()
    {
        ["degree 10 that is flat in every sample"] = () => { double[] line = Bezier(1, 0), hill = Square(Roots(0, .25, .5, .75, 1)); return Patch(Product(10, line, hill, 2e10)); },
        ["degree 5 along one side"] = () => Patch(Extruded(5, Ends(0, 5), [.. Enumerable.Range(0, 6).Select(i => (20d * i, i is 1 or 4 ? 12 * (2.5 - i) : 0))])),
        ["cubic along one side"] = () => Patch(Extruded(3, Ends(0, 3), (0, 0), (100d / 3, 50), (200d / 3, 0), (100, 0))),
        ["rough cubic of many spans"] = () => Patch(Rough(17, 5, 4)),
        ["weights that pull everything to one end"] = () => { var s = Extruded(3, Ends(0, 3), (0, 0), (30, 40), (60, -40), (100, 0)); for (var i = 0; i < 4; i++) s.Points[7 + 8 * i] = s.Points[3 + 8 * i] = Math.Pow(100, i); return Patch(s); },
        ["ridge inside a knot"] = () => Patch(Extruded(1, [0, .2, .2000000001, .2000000002, .8], (0, 0), (20, 0), (30, 10), (40, 0), (100, 0))),
        ["ridge without a width inside a knot"] = () => Patch(Extruded(1, [0, .2, .2000000001, .2000000002, .8], (0, 0), (20, 0), (20, 10), (20, 0), (100, 0))),
        ["surface torn at a knot"] = () => Patch(Extruded(1, [0, 1, 1, 2], (0, 0), (50, 0), (50, 5), (100, 5))),
        ["edge that jumps inside a knot"] = () => WithEdge([0, .2, .2000000001, .2000000002, .8], (0, 0), (20, 0), (30, -10), (40, 0), (100, 0)),
        ["edge that jumps inside its first knot"] = () => WithEdge([0, 1e-10, 2e-10, 1], (0, 0), (0, -10), (0, 0), (100, 0)),
        ["flat face in almost no part of its surface"] = () => Part(Flat(default, new(1e15, 0, 0), new(0, 100, 0)), 1e-13),
        ["round face in almost no part of its surface"] = () => Part(Extruded(2, [0, 0, 1, 1], (0, 0), (5e14, 1e3), (1e15, 0)), 1e-13),
        ["flat face with a side that swings to both sides"] = () =>
        {
            double[] x = [0, 100d / 3, 200d / 3, 100], y = [0, 50, 0, 0];
            var body = Patch(Flat(default, new(100, 0, 0), new(0, 100, 0))); var face = body.Faces[0];
            var trim = new CurveData(2, 3, Ends(0, 3), [.. Enumerable.Range(0, 4).SelectMany(i => new[] { x[i] / 100, y[i] / 100, 1 })]);
            return new([Edge(new(3, 3, Ends(0, 3), [.. Enumerable.Range(0, 4).SelectMany(i => new[] { x[i], y[i], 0, 1 })])), .. body.Edges[1..]], [face with { Loops = [[new(trim, 0, false), .. face.Loops[0][1..]]] }]);
        },
        ["cylinder with a trim that runs very unevenly"] = () => WithTrim(Cylinder(17, 50).Body, new(2, 1, [0, .403, .404, 1], [0, 0, 1, .001, 0, 1, 3.999, 0, 1, 4, 0, 1])),
        ["strip that folds back over itself"] = () => Patch(Extruded(1, [0, 1, 2], (0, 0), (100, 0), (20, 0))),
        ["patch with a corner that turns inwards"] = () => Patch(new(1, 1, 2, 2, [0, 1], [0, 1], [0, 0, 0, 1, 0, 100, 0, 1, 100, 0, 0, 1, 20, 20, 0, 1])),
        ["patch whose sides cross"] = () => Patch(new(1, 1, 2, 2, [0, 1], [0, 1], [0, 0, 0, 1, 100, 100, 0, 1, 100, 0, 0, 1, 0, 100, 0, 1])),
        ["star that crosses itself all over, and a square"] = () => Outlines([.. Enumerable.Range(0, 801).Select(i => OnCircle(i * 400, 801, 50))], [(100, 0), (105, 0), (105, 5), (100, 5)]),
        ["edge that is not where its face ends"] = () =>
        {
            var body = Cylinder(50, 200).Body; var points = (double[])body.Edges[0].Curve.Points.Clone();
            for (var i = 2; i < points.Length; i += 4) points[i] -= .02 * points[i - 1]; // tilted, its ends stay
            return body with { Edges = [body.Edges[0] with { Curve = body.Edges[0].Curve with { Points = points } }, .. body.Edges[1..]] };
        },
        ["cylinder as far away as numbers go"] = () => Moved(Cylinder(50, 200).Body, 1, new(1e200, 0, 0)),
        ["loop with a trim missing"] = () => { var body = Patch(Flat(default, new(100, 0, 0), new(0, 100, 0))); return body with { Faces = [body.Faces[0] with { Loops = [body.Faces[0].Loops[0][1..]] }] }; },
        ["trim without an edge where there is no pole"] = () => { var body = Cylinder(50, 200).Body; var face = body.Faces[0]; return body with { Faces = [face with { Loops = [[face.Loops[0][0] with { Edge = -1 }, .. face.Loops[0][1..]]] }] }; },
        ["pole far outside its surface"] = () => { var body = Cone(50, 120).Body; var face = body.Faces[0]; var loop = face.Loops[0]; return body with { Faces = [face with { Loops = [[loop[0], loop[1], new(new(2, 1, [0, 1, 2], [4, 1, 1, 4e12, 1, 1, 0, 1, 1]), -1, false), loop[3]]] }] }; },
    };

    public static TheoryData<string> OddNames() => [.. Odd.Keys];

    [Theory, MemberData(nameof(OddNames))]
    public void OddShapesAreRightOrRefused(string name)
    {
        var body = Odd[name](); var mesh = BodyMesher.Mesh([body], Tolerance, new())[0];
        if (mesh.Failure is null) { Assert.NotEmpty(mesh.Faces.SelectMany(f => f.Triangles)); IsRight(body, mesh, Tolerance); KeepsTheTrims(body, mesh, Tolerance); }
        else { Assert.DoesNotContain("unexpected", mesh.Failure); Assert.Empty(mesh.Faces); }
    }

    /// <summary>Work is counted, so these end everywhere alike, and well within a second on one thread.</summary>
    [Fact]
    public void TooMuchWorkIsRefusedAndCanBeCancelled()
    {
        var random = new Random(1); var cylinder = Cylinder(50, 200).Body;
        BodyData[] heavy =
        [
            Patch(Rough(60, 60, 20)),
            Outlines([.. Enumerable.Range(0, 3001).Select(i => OnCircle(i * 1500, 3001, 400))]),
            Outlines([.. Enumerable.Range(0, 300_000).Select(i => OnCircle(i, 300_000, 100 + 300 * random.NextDouble()))]),
            Outlines([.. Enumerable.Range(0, 30_000).Select(i => (i * 800d / 30_000 - 400, i % 2 == 0 ? 400d : -399)), (400, -400), (-400, -400)]),
            cylinder with { Faces = [.. Enumerable.Repeat(cylinder.Faces[0], 20_000)] },
        ];
        foreach (var mesh in BodyMesher.Mesh(heavy, Tolerance, new() { MaxDegreeOfParallelism = 4 })) Assert.Equal("a body needs too much work", mesh.Failure);
        foreach (var body in heavy)
        {
            using var source = new CancellationTokenSource(30);
            Assert.ThrowsAny<OperationCanceledException>(() => BodyMesher.Mesh([body], Tolerance, new() { MaxDegreeOfParallelism = 1, CancellationToken = source.Token }));
        }
    }

    /// <summary>Looked at with code that shares nothing with the mesher.</summary>
    private static void IsRight(BodyData body, BodyMesh mesh, double tolerance)
    {
        for (var f = 0; f < body.Faces.Length; f++)
        {
            var seen = Check.Look(body, 0, f, mesh.Faces[f], tolerance);
            Assert.InRange(seen.Deviation, 0, 1.02 * tolerance);
            Assert.InRange(seen.Area, seen.TrueArea * .98 - tolerance * seen.Around, seen.TrueArea * 1.02 + tolerance * seen.Around);
        }
        if (Check.Closed(body)) Assert.InRange(Check.Cracks(mesh).Gap, 0, .01 * tolerance);
    }

    /// <summary>Nothing of a face is missing, and no triangle lies outside its trims.</summary>
    private static void KeepsTheTrims(BodyData body, BodyMesh mesh, double tolerance)
    {
        for (var f = 0; f < body.Faces.Length; f++)
        {
            var (missing, extra) = Check.BothWays(body.Faces[f], mesh.Faces[f], tolerance);
            Assert.InRange(missing, 0, 1.02 * tolerance);
            Assert.InRange(extra, 0, 1.02 * tolerance);
        }
    }

    private static double[] Ends(double from, int degree) => [.. Enumerable.Repeat(from, degree), .. Enumerable.Repeat(from + 1, degree)];

    /// <summary>A line of (x, z) points, moved 100 along y.</summary>
    private static SurfaceData Extruded(int degree, double[] knots, params (double X, double Z)[] line) =>
        new(degree, 1, line.Length, 2, knots, [0, 1], [.. line.SelectMany(p => new[] { p.X, 0, p.Z, 1, p.X, 100, p.Z, 1 })]);

    /// <summary>A cubic surface with heights that follow no rule, 10 from one control point to the next.</summary>
    private static SurfaceData Rough(int countU, int countV, double high)
    {
        static double[] Knots(int n) => [0, 0, .. Enumerable.Range(0, n - 2).Select(i => (double)i), n - 3, n - 3];
        var random = new Random(5);
        return new(3, 3, countU, countV, Knots(countU), Knots(countV), [.. Enumerable.Range(0, countU * countV).SelectMany(i => new[] { 10d * (i / countV), 10 * (i % countV), high * random.NextDouble(), 1 })]);
    }

    /// <summary>Only U from 0 to a width.</summary>
    private static BodyData Part(SurfaceData s, double width)
    {
        Vector3 P(double u, double v) => At(s, u * width, v);
        return new([Edge(Line(P(0, 0), P(1, 0))), Edge(Line(P(1, 0), P(1, 1))), Edge(Line(P(1, 1), P(0, 1))), Edge(Line(P(0, 1), P(0, 0)))],
            [new(s, [[Trim(0, 0, width, 0, 0), Trim(width, 0, width, 1, 1), Trim(width, 1, 0, 1, 2), Trim(0, 1, 0, 0, 3)]])]);
    }

    /// <summary>A flat square with another line (x, y) along its lower side.</summary>
    private static BodyData WithEdge(double[] knots, params (double X, double Y)[] line)
    {
        var body = Patch(Flat(default, new(100, 0, 0), new(0, 100, 0)));
        return body with { Edges = [Edge(new(3, 1, knots, [.. line.SelectMany(p => new[] { p.X, p.Y, 0, 1 })])), .. body.Edges[1..]] };
    }

    private static BodyData WithTrim(BodyData body, CurveData trim)
    {
        var face = body.Faces[0]; var loop = face.Loops[0];
        return body with { Faces = [face with { Loops = [[loop[0] with { Curve = trim }, .. loop[1..]]] }, .. body.Faces[1..]] };
    }

    private static (double, double) OnCircle(long i, int of, double r) => (r * Math.Cos(2 * Math.PI * (i % of) / of), r * Math.Sin(2 * Math.PI * (i % of) / of));

    /// <summary>A flat face with straight sides. Each outline is one trim and one edge.</summary>
    private static BodyData Outlines(params (double X, double Y)[][] outlines)
    {
        CurveData Closed((double X, double Y)[] o, int size) => new(size, 1, [.. Enumerable.Range(0, o.Length + 1).Select(i => (double)i)],
            [.. o.Append(o[0]).SelectMany(p => size == 2 ? new[] { (p.X + 500) / 1000, (p.Y + 500) / 1000, 1 } : [p.X, p.Y, 0, 1])]);
        return new([.. outlines.Select(o => Edge(Closed(o, 3)))], [new(Flat(new(-500, -500, 0), new(1000, 0, 0), new(0, 1000, 0)), [.. outlines.Select((o, i) => new[] { new TrimData(Closed(o, 2), i, false) })])]);
    }

    // Polynomials by their powers, and as control points.

    private static double[] Roots(params double[] roots) => roots.Aggregate(new double[] { 1 }, (p, r) => Times(p, [-r, 1]));
    private static double[] Square(double[] p) => Times(p, p);
    private static double[] Times(double[] p, double[] q) { var r = new double[p.Length + q.Length - 1]; for (var i = 0; i < p.Length; i++) for (var j = 0; j < q.Length; j++) r[i + j] += p[i] * q[j]; return r; }
    private static double[] Bezier(double slope, double start) => [start, slope];
    private static double[] Control(double[] powers, int degree)
    {
        static double Choose(int n, int k) { var c = 1d; for (var i = 1; i <= k; i++) c = c * (n - k + i) / i; return c; }
        return [.. Enumerable.Range(0, degree + 1).Select(i => Enumerable.Range(0, Math.Min(i, powers.Length - 1) + 1).Sum(k => powers[k] * Choose(i, k) / Choose(degree, k)))];
    }

    /// <summary>(100 a(u), 100 a(v), high b(u) b(v)).</summary>
    private static SurfaceData Product(int degree, double[] a, double[] b, double high)
    {
        double[] x = Control(a, degree), z = Control(b, degree);
        return new(degree, degree, degree + 1, degree + 1, Ends(0, degree), Ends(0, degree), [.. from i in Enumerable.Range(0, degree + 1) from j in Enumerable.Range(0, degree + 1) from n in new[] { 100 * x[i], 100 * x[j], high * z[i] * z[j], 1 } select n]);
    }
}
