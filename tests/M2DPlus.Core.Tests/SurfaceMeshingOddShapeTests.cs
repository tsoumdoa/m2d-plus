using M2DPlus.Core.Experimental.SurfaceMeshing;
using M2DPlus.Core.Placement;
using Xunit;

namespace M2DPlus.Core.Tests;

/// <summary>Shapes that models hardly have. Each must come out right or be refused.</summary>
public sealed partial class SurfaceMeshingTests
{
    /// <summary>Why each is refused, or nothing when it must come out right. So no rule can hide that another one is gone.</summary>
    private static readonly Dictionary<string, (string? Refused, Func<BodyData> Make)> Odd = new()
    {
        ["degree 10 that is flat in every sample"] = ("a curve or surface has a degree above 3", () => { double[] line = Bezier(1, 0), hill = Square(Roots(0, .25, .5, .75, 1)); return Patch(Product(10, line, hill, 2e10)); }),
        ["degree 5 along one side"] = ("a curve or surface has a degree above 3", () => Patch(Extruded(5, Ends(0, 5), [.. Enumerable.Range(0, 6).Select(i => (20d * i, i is 1 or 4 ? 12 * (2.5 - i) : 0))]))),
        ["cubic along one side"] = (null, () => Patch(Extruded(3, Ends(0, 3), (0, 0), (100d / 3, 50), (200d / 3, 0), (100, 0)))),
        ["rough cubic of many spans"] = (null, () => Patch(Rough(17, 5, 4))),
        ["weights that pull everything to one end"] = ("weights are too different", () => { var s = Extruded(3, Ends(0, 3), (0, 0), (30, 40), (60, -40), (100, 0)); for (var i = 0; i < 4; i++) s.Points[7 + 8 * i] = s.Points[3 + 8 * i] = Math.Pow(100, i); return Patch(s); }),
        ["ridge inside a knot"] = ("knots are too close together", () => Patch(Extruded(1, [0, .2, .2000000001, .2000000002, .8], (0, 0), (20, 0), (30, 10), (40, 0), (100, 0)))),
        ["ridge without a width inside a knot"] = ("knots are too close together", () => Patch(Extruded(1, [0, .2, .2000000001, .2000000002, .8], (0, 0), (20, 0), (20, 10), (20, 0), (100, 0)))),
        ["surface torn at a knot"] = ("a knot occurs too often", () => Patch(Extruded(1, [0, 1, 1, 2], (0, 0), (50, 0), (50, 5), (100, 5)))),
        ["edge that jumps inside a knot"] = ("knots are too close together", () => WithEdge([0, .2, .2000000001, .2000000002, .8], false, (0, 0), (20, 0), (30, -10), (40, 0), (100, 0))),
        ["edge that jumps inside its first knot"] = ("knots are too close together", () => WithEdge([0, 1e-10, 2e-10, 1], false, (0, 0), (0, -10), (0, 0), (100, 0))),
        ["flat face in almost no part of its surface"] = (null, () => Part(Flat(default, new(1e15, 0, 0), new(0, 100, 0)), 1e-13)),
        ["round face in almost no part of its surface"] = ("a face uses too little of its surface", () => Part(Extruded(2, [0, 0, 1, 1], (0, 0), (5e14, 1e3), (1e15, 0)), 1e-13)),
        ["flat face with a side that swings to both sides"] = (null, () =>
        {
            double[] x = [0, 100d / 3, 200d / 3, 100], y = [0, 50, 0, 0];
            var body = Patch(Flat(default, new(100, 0, 0), new(0, 100, 0))); var face = body.Faces[0];
            var trim = new CurveData(2, 3, Ends(0, 3), [.. Enumerable.Range(0, 4).SelectMany(i => new[] { x[i] / 100, y[i] / 100, 1 })]);
            return new([Edge(new(3, 3, Ends(0, 3), [.. Enumerable.Range(0, 4).SelectMany(i => new[] { x[i], y[i], 0, 1 })])), .. body.Edges[1..]], [face with { Loops = [[new(trim, 0, false), .. face.Loops[0][1..]]] }]);
        }),
        ["cylinder with a trim that runs very unevenly"] = (null, () => WithTrim(Cylinder(17, 50).Body, new(2, 1, [0, .403, .404, 1], [0, 0, 1, .001, 0, 1, 3.999, 0, 1, 4, 0, 1]))),
        ["strip that folds back over itself"] = (null, () => Patch(Extruded(1, [0, 1, 2], (0, 0), (100, 0), (20, 0)))),
        ["patch with a corner that turns inwards"] = ("a surface turns back between two knots", () => Patch(new(1, 1, 2, 2, [0, 1], [0, 1], [0, 0, 0, 1, 0, 100, 0, 1, 100, 0, 0, 1, 20, 20, 0, 1]))),
        ["patch whose sides cross"] = ("a surface turns back between two knots", () => Patch(new(1, 1, 2, 2, [0, 1], [0, 1], [0, 0, 0, 1, 100, 100, 0, 1, 100, 0, 0, 1, 0, 100, 0, 1]))),
        ["star that crosses itself all over, and a square"] = ("the loops cross too often", () => Outlines([.. Enumerable.Range(0, 801).Select(i => OnCircle(i * 400, 801, 50))], [(100, 0), (105, 0), (105, 5), (100, 5)])),
        ["edge that is not on its flat cap"] = ("an edge is not on its flat face", () => Tilted(.02)),
        ["cylinder as far away as numbers go"] = ("a control point is not a number, too far away or has no weight", () => Moved(Cylinder(50, 200).Body, 1, new(1e200, 0, 0))),
        ["loop with a trim missing"] = ("a loop does not close", () => { var body = Patch(Flat(default, new(100, 0, 0), new(0, 100, 0))); return body with { Faces = [body.Faces[0] with { Loops = [body.Faces[0].Loops[0][1..]] }] }; }),
        ["trim without an edge where there is no pole"] = ("a trim without an edge is not at a pole", () => { var body = Cylinder(50, 200).Body; var face = body.Faces[0]; return body with { Faces = [face with { Loops = [[face.Loops[0][0] with { Edge = -1 }, .. face.Loops[0][1..]]] }] }; }),
        ["pole far outside its surface"] = (null, () => { var body = Cone(50, 120).Body; var face = body.Faces[0]; var loop = face.Loops[0]; return body with { Faces = [face with { Loops = [[loop[0], loop[1], new(new(2, 1, [0, 1, 2], [4, 1, 1, 4e12, 1, 1, 0, 1, 1]), -1, false), loop[3]]] }] }; }),
        ["edge that leaves the plane of a flat face"] = ("an edge is not on its flat face", () => { var body = Patch(Flat(default, new(100, 0, 0), new(0, 100, 0))); return body with { Edges = [Edge(new(3, 1, [0, 1, 2], [0, 0, 0, 1, 50, 0, 5, 1, 100, 0, 0, 1])), .. body.Edges[1..]] }; }),
        ["edge away from a round face"] = (null, () => { var body = Tilted(.02); return body with { Faces = [body.Faces[0]] }; }),
        ["cylinder with three quarters in a thousandth, edges that may be loose"] = (null, () => Uneven(2, 2)),
        ["thin cylinder with three quarters in a thousandth, edges that may be loose"] = (null, () => Uneven(.5, .5)),
        ["cylinder thinner than the tolerance with three quarters in a thousandth"] = ("an edge cannot be followed", () => Uneven(.05, 0)),
        ["polyline with a short high part"] = (null, () => WithEdge([0, .05, .1, .15, .2, 1], true, (0, 0), (10, .6), (10.1, .606), (20.1, .006), (20.2, 0), (100, 0))),
        ["polyline with a short high part in a millionth"] = (null, () => WithEdge([0, 1e-6, 2e-6, 3e-6, 4e-6, 1], true, (0, 0), (10, .6), (10.1, .606), (20.1, .006), (20.2, 0), (100, 0))),
        ["curved edge that runs unevenly"] = (null, () =>
        {
            double[] x = [0, 84, 32, 100], y = [0, 20, 28, 0], w = [1, 3.77, .64, 1];
            var body = Patch(Flat(default, new(100, 0, 0), new(0, 100, 0)));
            body = body with { Edges = [Edge(new(3, 3, Ends(0, 3), [.. Enumerable.Range(0, 4).SelectMany(i => new[] { w[i] * x[i], w[i] * y[i], 0, w[i] })])), .. body.Edges[1..]] };
            return WithTrim(body, new(2, 3, Ends(0, 3), [.. Enumerable.Range(0, 4).SelectMany(i => new[] { w[i] * x[i] / 100, w[i] * y[i] / 100, w[i] })]));
        }),
        ["trim that starts before its loose edge"] = (null, () => WithPoints(WithPoints(AlmostFlat(), 0, 2, p => p[0] = 1.5), 3, 2, p => p[0] = 1.5)),
        ["loose edge beside its trim"] = (null, () => Loose(.036, 2)),
        ["loose edge a little beside its trim"] = (null, () => Loose(.008, .5)),
        ["peak between two pairs of knots"] = ("knots are too close together", () =>
        {
            double[] k = [0, .2, .2000000001, .2000000002, 1];
            return Patch(new(1, 1, 5, 5, k, k, [.. Enumerable.Range(0, 25).SelectMany(i => new[] { 100 * k[i / 5], 100 * k[i % 5], i == 12 ? 10 : 0, 1 })]));
        }),
        ["narrow opening in a sheet of a kilometre"] = ("a face is too long for its narrow parts", () => Corrugated(512)),
        ["narrow opening in a sheet of a kilometre with sides in pieces"] = ("a face is too long for its narrow parts", () => Corrugated(512, 11)),
        ["narrow opening in a narrower sheet of a kilometre"] = (null, () => Corrugated(32)),
        ["steep arch"] = (null, () => Patch(Extruded(3, Ends(0, 3), (0, 0), (5, 20), (10, 20), (15, 0)))),
        ["steep arch that leans"] = (null, () => Patch(Extruded(3, Ends(0, 3), (0, 0), (4, 38), (6, 29), (10, 0)))),
        ["very steep arch"] = (null, () => Patch(Extruded(3, Ends(0, 3), (0, 0), (5, 60), (10, 60), (15, 0)))),
    };

    public static TheoryData<string> OddNames() => [.. Odd.Keys];

    [Theory, MemberData(nameof(OddNames))]
    public void OddShapesAreRightOrRefused(string name)
    {
        var body = Odd[name].Make(); var mesh = BodyMesher.Mesh([body], Tolerance, new())[0];
        Assert.Equal(Odd[name].Refused, mesh.Failure);
        if (mesh.Failure is not null) { Assert.Empty(mesh.Faces); return; }
        Assert.NotEmpty(mesh.Faces.SelectMany(f => f.Triangles)); IsRight(body, mesh, Tolerance); KeepsTheTrims(body, mesh, Tolerance); SaysWhereCornersAre(body, mesh, Tolerance);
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

    /// <summary>Nothing may look back over all pieces for each of them, which would take minutes here.</summary>
    [Fact]
    public void APoleOfVeryManyPiecesIsQuick()
    {
        const int pieces = 400_000; var body = Cone(50, 120).Body; var loop = body.Faces[0].Loops[0];
        body = body with { Faces = [body.Faces[0] with { Loops = [[loop[0], loop[1], .. Enumerable.Range(0, pieces).Select(i => new TrimData(Line2(4 - 4d * i / pieces, 1, 4 - 4d * (i + 1) / pieces, 1), -1, false)), loop[3]]] }] };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(BodyMesher.Mesh([body], Tolerance, new() { MaxDegreeOfParallelism = 1 })[0].Failure);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 10);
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

    /// <summary>Every corner is where its parameters say, and the boundary is made of the points of the edges, trim after trim.</summary>
    private static void SaysWhereCornersAre(BodyData body, BodyMesh mesh, double tolerance)
    {
        Assert.Equal(body.Edges.Length, mesh.Edges.Length);
        for (var f = 0; f < body.Faces.Length; f++)
        {
            var (face, made) = (body.Faces[f], mesh.Faces[f]);
            if (made.Points.Length == 0) continue;
            Vector3 P(double[] points, int i) => new(points[3 * i], points[3 * i + 1], points[3 * i + 2]);
            var flat = made.Parameters.Length == 0; Assert.True(flat || made.Parameters.Length == made.Points.Length / 3 * 2);
            double Off(int i) => Long(At(face.Surface, made.Parameters[2 * i], made.Parameters[2 * i + 1]) - P(made.Points, i));
            for (var i = 0; i < made.Parameters.Length / 2; i++) Assert.InRange(Off(i), 0, .751 * tolerance);
            var trims = face.Loops.SelectMany(loop => loop.Select((trim, i) => (Trim: trim, Last: i == loop.Length - 1, Before: i))).ToArray();
            Assert.Equal(trims.Length + 1, made.Trims.Length); Assert.Equal(flat ? 0 : made.Trims[^1], made.OnTrim.Length);
            for (var t = 0; t < trims.Length; t++)
            {
                var (trim, last, before) = trims[t]; int from = made.Trims[t], count = made.Trims[t + 1] - from;
                if (trim.Edge < 0) continue;
                var edge = mesh.Edges[trim.Edge]; var n = edge.At.Length - 1; Assert.Equal(n, count);
                for (var i = 0; i <= n; i++)
                {
                    var corner = i < n ? from + i : last ? made.Trims[t - before] : from + n;
                    // An edge too far from its face has other points than the face.
                    var away = Long(P(made.Points, corner) - P(edge.Points, trim.Reversed ? n - i : i));
                    Assert.True(away == 0 || away <= 2 * body.Edges[trim.Edge].Tolerance + tolerance || !flat && Off(corner) < 1e-3 * tolerance);
                    if (i == n || flat || trim.Curve is not { Degree: 1, Count: 2 }) continue;
                    var c = trim.Curve; var s = (made.OnTrim[corner] - c.Knots[0]) / (c.Knots[^1] - c.Knots[0]);
                    Assert.Equal(c.Points[0] + s * (c.Points[3] - c.Points[0]), made.Parameters[2 * corner], 6); Assert.Equal(c.Points[1] + s * (c.Points[4] - c.Points[1]), made.Parameters[2 * corner + 1], 6);
                }
            }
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

    /// <summary>A flat square with another line (x, y) along its lower side. The trim may follow it.</summary>
    private static BodyData WithEdge(double[] knots, bool follow, params (double X, double Y)[] line)
    {
        var body = Patch(Flat(default, new(100, 0, 0), new(0, 100, 0)));
        body = body with { Edges = [Edge(new(3, 1, knots, [.. line.SelectMany(p => new[] { p.X, p.Y, 0, 1 })])), .. body.Edges[1..]] };
        return follow ? WithTrim(body, new(2, 1, knots, [.. line.SelectMany(p => new[] { p.X / 100, p.Y / 100, 1 })])) : body;
    }

    private static BodyData WithPoints(BodyData body, int edge, double stated, Action<double[]> change)
    {
        var points = (double[])body.Edges[edge].Curve.Points.Clone(); change(points); var edges = (EdgeData[])body.Edges.Clone();
        edges[edge] = new(edges[edge].Curve with { Points = points }, stated); return body with { Edges = edges };
    }

    /// <summary>A cylinder whose lower edge is tilted. Its ends stay.</summary>
    private static BodyData Tilted(double slope) => WithPoints(Cylinder(50, 200).Body, 0, 0, p => { for (var i = 2; i < p.Length; i += 4) p[i] -= slope * p[i - 1]; });

    /// <summary>A cylinder with three quarters of its side in less than a thousandth of the parameters.</summary>
    private static BodyData Uneven(double r, double stated)
    {
        var body = Cylinder(r, 50).Body; var side = body.Faces[0];
        return new([body.Edges[0] with { Tolerance = stated }, body.Edges[1], body.Edges[2] with { Tolerance = stated }],
            [side with { Surface = side.Surface with { KnotsU = [0, 0, .001, .001, .002, .002, .003, .003, 4, 4] } }, .. body.Faces[1..]]);
    }

    private static BodyData AlmostFlat() => Patch(new(1, 1, 2, 2, [0, 1], [0, 1], [0, 0, 0, 1, 0, 100, 0, 1, 100, 0, 0, 1, 100, 100, .1, 1]));

    /// <summary>A twisted face whose lower trim is a bow, with a straight edge below it.</summary>
    private static BodyData Loose(double bow, double stated)
    {
        var body = WithPoints(AlmostFlat(), 0, stated, p => { p[2] = -.2; p[6] = -.2; });
        body = WithPoints(WithPoints(body, 1, .2, p => p[2] = -.2), 3, .2, p => p[2] = -.2);
        return WithTrim(body, new(2, 2, [0, 0, 1, 1], [0, 0, 1, .5, bow, 1, 1, 0, 1]));
    }

    /// <summary>A sheet of a kilometre with an opening of 0.8 by 6 mm. Its long sides may come in pieces.</summary>
    private static BodyData Corrugated(int waves, int pieces = 1)
    {
        var s = new SurfaceData(1, 1, 2, waves + 1, [0, 1], [.. Enumerable.Range(0, waves + 1).Select(i => (double)i)],
            [.. Enumerable.Range(0, 2 * (waves + 1)).SelectMany(i => new[] { i / (waves + 1) * 1e6, 10d * (i % (waves + 1)), 2 * (i % (waves + 1) % 2), 1 })]);
        var body = Patch(s); var face = body.Faces[0]; List<EdgeData> edges = [body.Edges[1], body.Edges[3]];
        TrimData Straight(double u, double v, double u1, double v1) { edges.Add(Edge(Line(At(s, u, v), At(s, u1, v1)))); return Trim(u, v, u1, v1, edges.Count - 1); }
        IEnumerable<TrimData> Side(double v, int from, double step) => Enumerable.Range(0, pieces).Select(i => Straight(from + step * i / pieces, v, from + step * (i + 1) / pieces, v));
        const double a = .5 - 4e-7, b = .5 + 4e-7, c = 10.2, d = 10.8;
        TrimData[][] loops =
        [
            [.. Side(0, 0, 1), face.Loops[0][1] with { Edge = 0 }, .. Side(waves, 1, -1), face.Loops[0][3] with { Edge = 1 }],
            [Straight(a, c, b, c), Straight(b, c, b, d), Straight(b, d, a, d), Straight(a, d, a, c)],
        ];
        return new([.. edges], [face with { Loops = loops }]);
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
