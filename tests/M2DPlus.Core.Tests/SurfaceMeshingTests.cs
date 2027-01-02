using M2DPlus.Core.Experimental.SurfaceMeshing;
using M2DPlus.Core.Placement;
using Xunit;

namespace M2DPlus.Core.Tests;

/// <summary>Bodies written by hand in millimetres, checked against the exact shape.</summary>
public sealed partial class SurfaceMeshingTests
{
    private const double Tolerance = .1;

    /// <param name="Distance">From any point to the exact shape.</param>
    /// <param name="Naked">Length of the edges that only one face has.</param>
    /// <param name="Good">Triangles of a good regular grid within the tolerance.</param>
    internal sealed record Shape(BodyData Body, Func<Vector3, double> Distance, double Area, double Naked, double Good);

    private static readonly Dictionary<string, Func<Shape>> Shapes = new()
    {
        ["long cylinder with caps"] = () => Cylinder(5, 3000),
        ["sphere"] = () => Sphere(80),
        ["torus"] = () => Torus(200, 30),
        ["cone with its tip"] = () => Cone(50, 120),
        ["plate with 100 holes"] = Plate,
        ["cylinder with a hole in its side"] = Pierced,
        ["twisted patch"] = Twisted,
        ["surface with a fold"] = Folded,
        ["wavy patch"] = Wavy,
        ["face with a slit"] = Slit,
        ["sphere little larger than the tolerance"] = () => Sphere(.15),
        ["cylinder smaller than the tolerance"] = () => Cylinder(.03, .05),
    };

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var shape in Shapes.Keys) foreach (var place in new[] { "here", "1 km away", "in metres" }) data.Add(shape, place);
        return data;
    }

    [Theory, MemberData(nameof(Cases))]
    public void TrianglesKeepTheShape(string name, string place)
    {
        var shape = Shapes[name]();
        var scale = place == "in metres" ? .001 : 1;
        var offset = place == "1 km away" ? new Vector3(6e5, -7e5, 4e5) : default;
        var mesh = BodyMesher.Mesh([Moved(shape.Body, scale, offset)], Tolerance * scale, new())[0];
        Assert.Null(mesh.Failure);
        Assert.Equal(shape.Body.Faces.Length, mesh.Faces.Length);

        double far = 0, area = 0, around = 0; var count = 0;
        var sides = new Dictionary<(Vector3, Vector3), int>();
        foreach (var face in mesh.Faces)
            for (var t = 0; t < face.Triangles.Length; t += 3, count++)
            {
                Vector3 P(int c) { var i = 3 * face.Triangles[t + c % 3]; return new(face.Points[i], face.Points[i + 1], face.Points[i + 2]); }
                Vector3 a = P(0), b = P(1), c = P(2);
                area += Long((b - a).Cross(c - a)) / 2 / (scale * scale);
                for (var i = 0; i <= 4; i++) for (var j = 0; i + j <= 4; j++)
                    far = Math.Max(far, shape.Distance((a + (b - a) * (i / 4d) + (c - a) * (j / 4d) - offset) * (1 / scale)));
                for (var k = 0; k < 3; k++)
                {
                    var side = (P(k), P(k + 1));
                    if (sides.ContainsKey((side.Item2, side.Item1))) side = (side.Item2, side.Item1);
                    sides[side] = sides.GetValueOrDefault(side) + 1;
                }
            }
        foreach (var (side, uses) in sides) if (uses % 2 == 1) around += Long(side.Item2 - side.Item1) / scale;

        Assert.InRange(far, 0, Tolerance * 1.0001);
        // A chord cuts off up to the tolerance, which is much of a small shape. Nothing overlaps, so nothing is added.
        var size = Math.Sqrt(shape.Area);
        Assert.InRange(area, shape.Area * (size < 2 ? .7 : .99), shape.Area * 1.001);
        Assert.InRange(around, shape.Naked * .995, shape.Naked * 1.0001 + 1e-9);
        Assert.InRange(count, 1, 2 * shape.Good);
        KeepsTheTrims(Moved(shape.Body, scale, offset), mesh, Tolerance * scale); SaysWhereCornersAre(Moved(shape.Body, scale, offset), mesh, Tolerance * scale);
    }

    [Fact]
    public void ThreadsDoNotChangeTheResult()
    {
        BodyData[] bodies = [.. Shapes.Values.Select(s => s().Body)];
        var one = BodyMesher.Mesh(bodies, Tolerance, new() { MaxDegreeOfParallelism = 1 });
        var many = BodyMesher.Mesh(bodies, Tolerance, new() { MaxDegreeOfParallelism = 8 });
        for (var b = 0; b < bodies.Length; b++)
            for (var f = 0; f < one[b].Faces.Length; f++)
            {
                Assert.Equal(one[b].Faces[f].Points, many[b].Faces[f].Points);
                Assert.Equal(one[b].Faces[f].Triangles, many[b].Faces[f].Triangles);
            }
    }

    [Fact]
    public void ATighterToleranceIsKeptToo()
    {
        var shape = Wavy();
        var coarse = BodyMesher.Mesh([shape.Body], 1, new())[0].Faces[0]; var fine = BodyMesher.Mesh([shape.Body], .01, new())[0].Faces[0];
        // Triangles grow with one over the tolerance.
        Assert.InRange(fine.Triangles.Length / (double)coarse.Triangles.Length, 40, 250);
    }

    /// <summary>Where an edge is too far from a face, the face stays on its own surface.</summary>
    [Fact]
    public void AFaceDoesNotFollowALooseEdge()
    {
        var body = Cylinder(50, 200).Body;
        var edge = body.Edges[0]; var points = (double[])edge.Curve.Points.Clone();
        for (var i = 0; i < points.Length; i += 4) points[i + 2] -= 3 * points[i + 3];
        body = body with { Edges = [edge with { Curve = edge.Curve with { Points = points }, Tolerance = 3 }, .. body.Edges[1..]] };
        var mesh = BodyMesher.Mesh([body], Tolerance, new())[0];
        Assert.Null(mesh.Failure);
        foreach (var face in mesh.Faces) for (var i = 2; i < face.Points.Length; i += 3) Assert.InRange(face.Points[i], -Tolerance, 200 + Tolerance);
    }

    [Fact]
    public void BadGeometryFailsAlone()
    {
        var good = Sphere(10).Body; var face = good.Faces[0];
        BodyData With(FaceData f) => good with { Faces = [f] };
        var nan = (double[])face.Surface.Points.Clone(); nan[5] = double.NaN;
        var weightless = (double[])face.Surface.Points.Clone(); weightless[7] = 0;
        BodyData[] bodies =
        [
            good,
            With(face with { Surface = face.Surface with { Points = nan } }),
            With(face with { Surface = face.Surface with { Points = weightless } }),
            With(face with { Surface = face.Surface with { KnotsU = [0, 1] } }),
            With(face with { Surface = face.Surface with { Points = [1, 2, 3, 1] } }),
            With(face with { Loops = [] }),
            With(face with { Loops = [[face.Loops[0][0] with { Edge = 7 }]] }),
            With(face with { Loops = [[new(Line2(0, 0, 4, 0), -1, false)]] }),
            new([], []),
            good,
        ];
        var told = new long[bodies.Length];
        var meshes = BodyMesher.Mesh(bodies, Tolerance, new(), (b, n) => told[b] = n);
        for (var b = 0; b < bodies.Length; b++)
            if (b is 0 or 8 or 9) { Assert.Null(meshes[b].Failure); Assert.Equal(meshes[b].Faces.Sum(f => f.Triangles.Length / 3), told[b]); }
            else { Assert.NotNull(meshes[b].Failure); Assert.DoesNotContain("unexpected", meshes[b].Failure); Assert.Empty(meshes[b].Faces); }
    }

    [Fact]
    public void OnlyCancellationAndTheCallersOwnErrorsEscape()
    {
        BodyData[] bodies = [.. Enumerable.Repeat(Sphere(10).Body, 20)];
        Assert.Throws<TimeoutException>(() => BodyMesher.Mesh(bodies, Tolerance, new(), (_, _) => throw new TimeoutException()));
        Assert.ThrowsAny<OperationCanceledException>(() => BodyMesher.Mesh(bodies, Tolerance, new() { CancellationToken = new(true) }));
        using var source = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => BodyMesher.Mesh(bodies, Tolerance, new() { CancellationToken = source.Token }, (_, _) => source.Cancel()));
        Assert.Empty(BodyMesher.Mesh([], Tolerance, new()));
    }

    // Shapes. Round ones are exact: a full circle is four arcs, one for each unit of its parameter.

    private static readonly double Half = Math.Sqrt(.5);
    private static readonly double[] Round = [0, 0, 1, 1, 2, 2, 3, 3, 4, 4];
    private static readonly (double X, double Y, double W)[] Corners =
        [(1, 0, 1), (1, 1, Half), (0, 1, 1), (-1, 1, Half), (-1, 0, 1), (-1, -1, Half), (0, -1, 1), (1, -1, Half), (1, 0, 1)];

    private static int ChordsAround(double radius) => Math.Max(8, (int)Math.Ceiling(Math.PI / Math.Acos(Math.Max(0, 1 - Tolerance / radius))));

    internal static Shape Cylinder(double r, double length)
    {
        EdgeData[] edges = [Edge(Circle(r, 0)), Edge(Line(new(r, 0, 0), new(r, 0, length))), Edge(Circle(r, length))];
        var side = new FaceData(Turned((r, 0, 1), (r, length, 1), [0, 1], 1), [[Trim(0, 0, 4, 0, 0), Trim(4, 0, 4, 1, 1), Trim(4, 1, 0, 1, 2, true), Trim(0, 1, 0, 0, 1, true)]]);
        FaceData Cap(double z, int edge) => new(Flat(new(-2 * r, -2 * r, z), new(4 * r, 0, 0), new(0, 4 * r, 0)), [[new(Circle2(.5, .5, .25), edge, false)]]);
        var n = ChordsAround(r);
        return new(new(edges, [side, Cap(0, 0), Cap(length, 2)]),
            p => { double out1 = Math.Sqrt(p.X * p.X + p.Y * p.Y) - r, along = Math.Max(-p.Z, p.Z - length); return Math.Min(Hypot(out1, Math.Max(0, along)), Hypot(Math.Max(0, out1), Math.Min(Math.Abs(p.Z), Math.Abs(p.Z - length)))); },
            2 * Math.PI * r * (length + r), 0, 4 * n - 4);
    }

    internal static Shape Sphere(double r)
    {
        // V goes over the half circle from pole to pole.
        var surface = Turned2([(0, -r, 1), (r, -r, Half), (r, 0, 1), (r, r, Half), (0, r, 1)], [0, 0, 1, 1, 2, 2], 2);
        var seam = Row(surface, 0);
        var loop = new[] { new TrimData(Line2(0, 0, 4, 0), -1, false), Trim(4, 0, 4, 2, 0), new TrimData(Line2(4, 2, 0, 2), -1, false), Trim(0, 2, 0, 0, 0, true) };
        // Half the tolerance for each direction.
        double around = Math.Max(8, 2 * Math.PI / Math.Sqrt(4 * Tolerance / r));
        return new(new([Edge(seam)], [new(surface, [loop])]), p => Math.Abs(p.Length - r), 4 * Math.PI * r * r, 0, around * around);
    }

    internal static Shape Torus(double big, double r)
    {
        var surface = Turned2([.. Corners.Select(c => (big + r * c.X, r * c.Y, c.W))], Round, 2);
        EdgeData[] edges = [Edge(Circle(big + r, 0)), Edge(Row(surface, 0))];
        TrimData[] loop = [Trim(0, 0, 4, 0, 0), Trim(4, 0, 4, 4, 1), Trim(4, 4, 0, 4, 0, true), Trim(0, 4, 0, 0, 1, true)];
        var good = 2 * (2 * Math.PI / Math.Sqrt(4 * Tolerance / (big + r))) * (2 * Math.PI / Math.Sqrt(4 * Tolerance / r));
        return new(new(edges, [new(surface, [loop])]), p => Math.Abs(Hypot(Math.Sqrt(p.X * p.X + p.Y * p.Y) - big, p.Z) - r), 4 * Math.PI * Math.PI * big * r, 0, good);
    }

    internal static Shape Cone(double r, double high)
    {
        var surface = Turned((r, 0, 1), (0, high, 1), [0, 1], 1);
        EdgeData[] edges = [Edge(Circle(r, 0)), Edge(Line(new(r, 0, 0), new(0, 0, high)))];
        TrimData[] loop = [Trim(0, 0, 4, 0, 0), Trim(4, 0, 4, 1, 1), new(Line2(4, 1, 0, 1), -1, false), Trim(0, 1, 0, 0, 1, true)];
        var slant = Hypot(r, high);
        return new(new(edges, [new(surface, [loop])]), p => Math.Abs((Math.Sqrt(p.X * p.X + p.Y * p.Y) - r) * high + p.Z * r) / slant, Math.PI * r * slant, 2 * Math.PI * r, ChordsAround(r));
    }

    /// <summary>A solid: two large faces with holes, four sides and a hundred round walls.</summary>
    internal static Shape Plate()
    {
        const double size = 1000, thick = 12, r = 20;
        var edges = new List<EdgeData>(); var faces = new List<FaceData>();
        var loops = new[] { new List<TrimData[]>(), new List<TrimData[]>() };
        Vector3[] corner = [new(0, 0, 0), new(size, 0, 0), new(size, size, 0), new(0, size, 0)]; var up = new Vector3(0, 0, thick);
        for (var i = 0; i < 4; i++) { edges.Add(Edge(Line(corner[i], corner[(i + 1) % 4]))); edges.Add(Edge(Line(corner[i] + up, corner[(i + 1) % 4] + up))); edges.Add(Edge(Line(corner[i], corner[i] + up))); }
        for (var level = 0; level < 2; level++) loops[level].Add([.. Enumerable.Range(0, 4).Select(i => Trim(corner[i].X / size, corner[i].Y / size, corner[(i + 1) % 4].X / size, corner[(i + 1) % 4].Y / size, 3 * i + level))]);
        for (var i = 0; i < 4; i++)
            faces.Add(new(Flat(corner[i], corner[(i + 1) % 4] - corner[i], up), [[Trim(0, 0, 1, 0, 3 * i), Trim(1, 0, 1, 1, 3 * ((i + 1) % 4) + 2), Trim(1, 1, 0, 1, 3 * i + 1, true), Trim(0, 1, 0, 0, 3 * i + 2, true)]]));
        for (var i = 0; i < 100; i++)
        {
            var middle = new Vector3(50 + 100 * (i % 10), 50 + 100 * (i / 10), 0); var first = edges.Count;
            edges.Add(Edge(Moved(Circle(r, 0), 1, middle))); edges.Add(Edge(Moved(Circle(r, thick), 1, middle))); edges.Add(Edge(Line(middle + new Vector3(r, 0, 0), middle + new Vector3(r, 0, thick))));
            for (var level = 0; level < 2; level++) loops[level].Add([new(Circle2(middle.X / size, middle.Y / size, r / size), first + level, false)]);
            faces.Add(new(Moved(Turned((r, 0, 1), (r, thick, 1), [0, 1], 1), 1, middle), [[Trim(0, 0, 4, 0, first), Trim(4, 0, 4, 1, first + 2), Trim(4, 1, 0, 1, first + 1, true), Trim(0, 1, 0, 0, first + 2, true)]]));
        }
        for (var level = 0; level < 2; level++) faces.Add(new(Flat(up * level, new(size, 0, 0), new(0, size, 0)), [.. loops[level]]));
        double Distance(Vector3 p)
        {
            double x = (p.X % 100 + 100) % 100 - 50, y = (p.Y % 100 + 100) % 100 - 50, wall = Math.Abs(Hypot(x, y) - r);
            var level = Math.Min(Math.Abs(p.Z), Math.Abs(p.Z - thick));
            return Math.Min(Math.Min(wall, Hypot(x, y) >= r ? level : double.MaxValue), Math.Min(Math.Min(Math.Abs(p.X), Math.Abs(p.X - size)), Math.Min(Math.Abs(p.Y), Math.Abs(p.Y - size))));
        }
        var n = ChordsAround(r);
        return new(new([.. edges], [.. faces]), Distance, 2 * (size * size - 100 * Math.PI * r * r) + 4 * size * thick + 100 * 2 * Math.PI * r * thick, 0, 2 * (4 + 100 * n + 200 - 2) + 8 + 200 * n);
    }

    /// <summary>The hole is round in parameters. Its edge is a curve through many points of it, so trim and edge are not in proportion.</summary>
    internal static Shape Pierced()
    {
        const double r = 60, length = 400, across = .6, up = .2;
        var surface = Turned((r, 0, 1), (r, length, 1), [0, 1], 1);
        Vector3 OnHole(double t) { var a = 2 * Math.PI * (t + .05 * Math.Sin(2 * Math.PI * t)); return At(surface, 2 + across * Math.Cos(a), .5 + up * Math.Sin(a)); }
        EdgeData[] edges = [Edge(Circle(r, 0)), Edge(Line(new(r, 0, 0), new(r, 0, length))), Edge(Circle(r, length)), Edge(Through(OnHole, 64), 1e-3)];
        var hole = Circle2(0, 0, 1).Points.Chunk(3).SelectMany(p => new[] { 2 * p[2] + across * p[0], .5 * p[2] + up * p[1], p[2] }).ToArray();
        TrimData[] outer = [Trim(0, 0, 4, 0, 0), Trim(4, 0, 4, 1, 1), Trim(4, 1, 0, 1, 2, true), Trim(0, 1, 0, 0, 1, true)];
        double gone = 0, around = 0; const int steps = 4000;
        for (var i = 0; i < steps; i++)
        {
            double v = .5 + up * (2 * (i + .5) / steps - 1), half = across * Math.Sqrt(1 - Math.Pow((v - .5) / up, 2)); Vector3 a = At(surface, 2 - half, v), b = At(surface, 2 + half, v);
            gone += r * 2 * Math.Asin(Math.Min(1, (b - a).Length / 2 / r)) * length * 2 * up / steps;
            around += (OnHole((i + 1d) / steps) - OnHole((double)i / steps)).Length;
        }
        var n = ChordsAround(r);
        // Each piece of the hole adds a triangle, and about as many points again are needed to reach it from the ends.
        return new(new(edges, [new(surface, [outer, [new(new(2, 2, Round, hole), 3, false)]])]), p => Math.Abs(Hypot(p.X, p.Y) - r), 2 * Math.PI * r * length - gone, 4 * Math.PI * r + around, 4 * n);
    }

    internal static Shape Twisted()
    {
        const double size = 400, lift = 150;
        var surface = new SurfaceData(1, 1, 2, 2, [0, 1], [0, 1], [0, 0, 0, 1, 0, size, 0, 1, size, 0, 0, 1, size, size, lift, 1]);
        var area = Sum(surface, out var around);
        // A cell of h by k lies h k lift / size² / 4 off in its middle.
        return new(Patch(surface), Closest(surface), area, around, 2 * lift / (4 * Tolerance));
    }

    private static Shape Folded()
    {
        var surface = new SurfaceData(1, 1, 3, 2, [0, 1, 2], [0, 1], [0, 0, 0, 1, 0, 300, 0, 1, 100, 0, 60, 1, 100, 300, 60, 1, 200, 0, 0, 1, 200, 300, 0, 1]);
        var slope = Hypot(100, 60);
        return new(Patch(surface), Closest(surface), 2 * slope * 300, 600 + 4 * slope, 4);
    }

    internal static Shape Wavy()
    {
        const int n = 7; var points = new List<double>();
        for (var i = 0; i < n; i++) for (var j = 0; j < n; j++) points.AddRange([40 * i, 40 * j, 4 * Math.Sin(i * 1.1) * Math.Cos(j * .9), 1]);
        double[] knots = [0, 0, 0, 1, 2, 3, 4, 4, 4];
        var surface = new SurfaceData(3, 3, n, n, knots, knots, [.. points]);
        var area = Sum(surface, out var around);
        // The sharpest bend everywhere, half the tolerance for each direction.
        double u = 0, v = 0; const double d = 1e-3;
        for (var i = 1; i < 40; i++) for (var j = 1; j < 40; j++)
        {
            double a = i / 10d, b = j / 10d; var mid = At(surface, a, b) * 2;
            u = Math.Max(u, (At(surface, a - d, b) + At(surface, a + d, b) - mid).Length / (d * d)); v = Math.Max(v, (At(surface, a, b - d) + At(surface, a, b + d) - mid).Length / (d * d));
        }
        return new(Patch(surface), Closest(surface), area, around, 2 * 4 * Math.Sqrt(u / (4 * Tolerance)) * 4 * Math.Sqrt(v / (4 * Tolerance)));
    }

    /// <summary>A quarter of a cylinder, cut open from the middle of one end.</summary>
    private static Shape Slit()
    {
        const double r = 90, length = 200;
        var whole = Turned((r, 0, 1), (r, length, 1), [0, 1], 1);
        var surface = new SurfaceData(2, 1, 3, 2, [0, 0, 1, 1], [0, 1], whole.Points[..24]);
        CurveData Arc(double z) => new(3, 2, [0, 0, 1, 1], Circle(r, z).Points[..12]);
        Vector3 P(double u, double v) => At(surface, u, v);
        // Both halves of the first end use the whole arc's points, cut in two (de Casteljau).
        double[] a = Arc(0).Points[..4], b = Arc(0).Points[4..8], c = Arc(0).Points[8..12], ab = Mean(a, b), bc = Mean(b, c), mid = Mean(ab, bc);
        EdgeData[] edges =
        [
            Edge(new(3, 2, [0, 0, .5, .5], [.. a, .. ab, .. mid])), Edge(new(3, 2, [.5, .5, 1, 1], [.. mid, .. bc, .. c])), Edge(Line(P(.5, 0), P(.5, .6))),
            Edge(Line(P(1, 0), P(1, 1))), Edge(Arc(length)), Edge(Line(P(0, 0), P(0, 1))),
        ];
        TrimData[] loop = [Trim(0, 0, .5, 0, 0), Trim(.5, 0, .5, .6, 2), Trim(.5, .6, .5, 0, 2, true), Trim(.5, 0, 1, 0, 1), Trim(1, 0, 1, 1, 3), Trim(1, 1, 0, 1, 4, true), Trim(0, 1, 0, 0, 5, true)];
        return new(new(edges, [new(surface, [loop])]), p => Math.Abs(Hypot(p.X, p.Y) - r), Math.PI / 2 * r * length, Math.PI * r + 2 * length, 2 * ChordsAround(r) / 4d + 4);
        static double[] Mean(double[] p, double[] q) => [.. p.Zip(q, (x, y) => (x + y) / 2)];
    }

    // Parts of shapes.

    private static double Long(Vector3 v) => Math.Sqrt(v.Dot(v));
    private static double Hypot(double a, double b) => Math.Sqrt(a * a + b * b);
    internal static EdgeData Edge(CurveData curve, double tolerance = 0) => new(curve, tolerance);
    internal static CurveData Line(Vector3 a, Vector3 b) => new(3, 1, [0, 1], [a.X, a.Y, a.Z, 1, b.X, b.Y, b.Z, 1]);
    private static CurveData Line2(double u, double v, double u1, double v1) => new(2, 1, [0, 1], [u, v, 1, u1, v1, 1]);
    internal static TrimData Trim(double u, double v, double u1, double v1, int edge, bool reversed = false) => new(Line2(u, v, u1, v1), edge, reversed);
    internal static CurveData Circle(double r, double z) => new(3, 2, Round, [.. Corners.SelectMany(c => new[] { r * c.X * c.W, r * c.Y * c.W, z * c.W, c.W })]);
    private static CurveData Circle2(double u, double v, double r) => new(2, 2, Round, [.. Corners.SelectMany(c => new[] { (u + r * c.X) * c.W, (v + r * c.Y) * c.W, c.W })]);

    internal static SurfaceData Flat(Vector3 o, Vector3 x, Vector3 y) =>
        new(1, 1, 2, 2, [0, 1], [0, 1], [.. new[] { o, o + y, o + x, o + x + y }.SelectMany(p => new[] { p.X, p.Y, p.Z, 1 })]);

    /// <summary>A profile (radius, height, weight) turned round the z axis. U goes round.</summary>
    private static SurfaceData Turned2((double R, double Z, double W)[] profile, double[] knots, int degree) => new(2, degree, 9, profile.Length, Round, knots,
        [.. Corners.SelectMany(c => profile.SelectMany(p => { var w = c.W * p.W; return new[] { p.R * c.X * w, p.R * c.Y * w, p.Z * w, w }; }))]);

    private static SurfaceData Turned((double, double, double) a, (double, double, double) b, double[] knots, int degree) => Turned2([a, b], knots, degree);

    /// <summary>The curve along V at the start of U.</summary>
    private static CurveData Row(SurfaceData s, int u) => new(3, s.DegreeV, s.KnotsV, s.Points[(4 * u * s.CountV)..(4 * (u + 1) * s.CountV)]);

    /// <summary>A whole surface with its four border curves as edges.</summary>
    private static BodyData Patch(SurfaceData s)
    {
        CurveData Column(int v) => new(3, s.DegreeU, s.KnotsU, [.. Enumerable.Range(0, s.CountU).SelectMany(u => s.Points.Skip(4 * (u * s.CountV + v)).Take(4))]);
        double u0 = s.KnotsU[0], u1 = s.KnotsU[^1], v0 = s.KnotsV[0], v1 = s.KnotsV[^1];
        return new([Edge(Column(0)), Edge(Row(s, s.CountU - 1)), Edge(Column(s.CountV - 1)), Edge(Row(s, 0))],
            [new(s, [[Trim(u0, v0, u1, v0, 0), Trim(u1, v0, u1, v1, 1), Trim(u1, v1, u0, v1, 2, true), Trim(u0, v1, u0, v0, 3, true)]])]);
    }

    /// <summary>A smooth cubic through the points of a function from 0 to 1.</summary>
    private static CurveData Through(Func<double, Vector3> f, int pieces)
    {
        var points = new List<double>(); var knots = new List<double> { 0, 0, 0 };
        void Put(Vector3 p) => points.AddRange([p.X, p.Y, p.Z, 1]);
        for (var i = 0; i < pieces; i++)
        {
            double a = (double)i / pieces, b = (i + 1d) / pieces, d = 1e-5, third = 1d / pieces / 3;
            if (i == 0) Put(f(0));
            Put(f(a) + (f(a + d) - f(a - d)) * (third / (2 * d))); Put(f(b) - (f(b + d) - f(b - d)) * (third / (2 * d))); Put(f(b));
            knots.AddRange([b, b, b]);
        }
        return new(3, 3, [.. knots], [.. points]);
    }

    // The exact surface, by de Boor's scheme.

    internal static Vector3 At(SurfaceData s, double u, double v)
    {
        int p = s.DegreeU, i0 = Span(s.KnotsU, p, u) - p + 1, j = Span(s.KnotsV, s.DegreeV, v);
        Span<double> row = stackalloc double[4 * (p + 1)], rest = stackalloc double[4 * (s.DegreeV + 1)];
        for (var i = 0; i <= p; i++)
        {
            s.Points.AsSpan(4 * ((i0 + i) * s.CountV + j - s.DegreeV + 1), rest.Length).CopyTo(rest);
            Blend(s.KnotsV, s.DegreeV, j, v, rest); rest[^4..].CopyTo(row[(4 * i)..]);
        }
        Blend(s.KnotsU, p, i0 + p - 1, u, row);
        return new(row[^4] / row[^1], row[^3] / row[^1], row[^2] / row[^1]);
    }

    private static int Span(double[] knots, int p, double t)
    {
        int span = p - 1, last = knots.Length - p - 1;
        while (span < last && t >= knots[span + 1]) span++;
        return span;
    }

    /// <summary>Leaves the point in the last four numbers.</summary>
    private static void Blend(double[] knots, int p, int span, double t, Span<double> d)
    {
        for (var r = 1; r <= p; r++) for (var j = p; j >= r; j--)
        {
            double lo = knots[span - p + j], a = (t - lo) / (knots[span + j - r + 1] - lo);
            for (var c = 0; c < 4; c++) d[4 * j + c] = (1 - a) * d[4 * j - 4 + c] + a * d[4 * j + c];
        }
    }

    /// <summary>The distance to a surface: the nearest of many places, then from tangent plane to tangent plane.</summary>
    private static Func<Vector3, double> Closest(SurfaceData s)
    {
        const int n = 24; double u0 = s.KnotsU[0], v0 = s.KnotsV[0], u1 = s.KnotsU[^1], v1 = s.KnotsV[^1], du = (u1 - u0) / n, dv = (v1 - v0) / n;
        var places = new Vector3[(n + 1) * (n + 1)];
        for (var i = 0; i <= n; i++) for (var j = 0; j <= n; j++) places[i * (n + 1) + j] = At(s, u0 + i * du, v0 + j * dv);
        return p =>
        {
            var k = 0; var near = double.MaxValue;
            for (var i = 0; i < places.Length; i++) { var d = places[i] - p; var l = d.Dot(d); if (l < near) { near = l; k = i; } }
            double u = u0 + k / (n + 1) * du, v = v0 + k % (n + 1) * dv, best = Math.Sqrt(near);
            for (var round = 0; round < 8 && best > .3 * Tolerance; round++)
            {
                // Looks inwards at a border.
                double a = u + 1e-4 * du > u1 ? -1e-4 * du : 1e-4 * du, b = v + 1e-4 * dv > v1 ? -1e-4 * dv : 1e-4 * dv;
                var at = At(s, u, v); Vector3 x = (At(s, u + a, v) - at) / a, y = (At(s, u, v + b) - at) / b, d = p - at;
                double e = x.Dot(x), f = x.Dot(y), g = y.Dot(y), q = d.Dot(x), r = d.Dot(y), det = e * g - f * f;
                u = Math.Clamp(u + (q * g - r * f) / det, u0, u1); v = Math.Clamp(v + (r * e - q * f) / det, v0, v1);
                best = Math.Min(best, Long(p - At(s, u, v)));
            }
            return best;
        };
    }

    private static double Sum(SurfaceData s, out double around)
    {
        const int n = 300; double area = 0, u0 = s.KnotsU[0], v0 = s.KnotsV[0], du = (s.KnotsU[^1] - u0) / n, dv = (s.KnotsV[^1] - v0) / n; around = 0;
        var row = new Vector3[n + 1]; var before = new Vector3[n + 1];
        for (var i = 0; i <= n; i++)
        {
            for (var j = 0; j <= n; j++) row[j] = At(s, u0 + i * du, v0 + j * dv);
            for (var j = 1; j <= n; j++) { if (i > 0) area += Long((row[j] - before[j - 1]).Cross(row[j - 1] - before[j])) / 2; if (i is 0 or n) around += (row[j] - row[j - 1]).Length; }
            if (i > 0) around += (row[0] - before[0]).Length + (row[n] - before[n]).Length;
            (row, before) = (before, row);
        }
        return area;
    }

    internal static BodyData Moved(BodyData body, double scale, Vector3 by) => new(
        [.. body.Edges.Select(e => new EdgeData(Moved(e.Curve, scale, by), e.Tolerance * scale))],
        [.. body.Faces.Select(f => f with { Surface = Moved(f.Surface, scale, by) })]);
    private static CurveData Moved(CurveData c, double scale, Vector3 by) => c with { Points = Moved(c.Points, scale, by) };
    private static SurfaceData Moved(SurfaceData s, double scale, Vector3 by) => s with { Points = Moved(s.Points, scale, by) };
    private static double[] Moved(double[] points, double scale, Vector3 by) =>
        [.. points.Chunk(4).SelectMany(p => new[] { p[0] * scale + by.X * p[3], p[1] * scale + by.Y * p[3], p[2] * scale + by.Z * p[3], p[3] })];
}
