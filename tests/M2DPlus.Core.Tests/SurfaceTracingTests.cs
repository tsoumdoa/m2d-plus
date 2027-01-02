using System.Runtime.CompilerServices;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.SurfaceMeshing;
using M2DPlus.Core.Experimental.SurfaceTracing;
using M2DPlus.Core.Placement;
using Xunit;

namespace M2DPlus.Core.Tests;

// Outlines and cuts of the same shapes. Code that shares nothing with the tracer judges each curve and looks for missing ones.
public sealed partial class SurfaceMeshingTests
{
    /// <summary>How far a traced curve may be from the true one.</summary>
    private const double Near = .01;

    private static readonly Vector3[] Directions =
    [
        new(-11200, 13400, -2300), new(4, 7, 6), new(-3, -5, 1), new(0, 0, -1), new(0, 1, 0), new(-1, 0, 0), // the last three go through poles, seams and knots
        new(1e-9, 1e-9, -1), new(1e-7, 1, 0), new(1e-5, 1, -1e-5), new(-1, 1e-3, 1e-4), new(1, 1, 0),
    ];

    // Several classes, because those run side by side.
    public sealed class TracedOutlines
    {
        [Theory, MemberData(nameof(Cases), MemberType = typeof(SurfaceMeshingTests))]
        public void OutlinesAreTrueAndComplete(string name, string place)
        {
            double scale = place == "in metres" ? .001 : 1; var body = Moved(Shapes[name]().Body, scale, place == "1 km away" ? new(6e5, -7e5, 4e5) : default);
            // Two ends closer than the tolerance become one, which bends the outline of the smallest ball a little.
            foreach (var view in place == "here" ? Directions : Directions[..6]) Outlined(body, view, scale, name.StartsWith("sphere little") ? 1.2 * Near : Near);
        }

    }

    public sealed class KnownOutlines
    {
        /// <summary>The lines of known shapes: how many folds and stretches of edges, and how long both are together. Of two rims in one place only the one that is seen counts.</summary>
        private static readonly Dictionary<string, (Func<BodyData> Make, Vector3 View, int Folds, int Edges, double Length)> Known = new()
        {
            ["cylinder with its seam on the outline"] = (() => Cylinder(50, 200).Body, new(0, 1, 0), 1, 3, 400 + 100 * Math.PI),
            ["cylinder from above"] = (() => Cylinder(50, 200).Body, new(0, 0, -1), 0, 1, 100 * Math.PI),
            ["cylinder at an angle"] = (() => Cylinder(50, 200).Body, new(1, 2, -2), 2, 3, 400 + 100 * Math.PI),
            ["cylinder almost along its axis"] = (() => Cylinder(50, 200).Body, new(1e-5, 2e-5, -1), 0, 3, 100 * Math.PI),
            ["cone from above"] = (() => Cone(50, 120).Body, new(0, 0, -1), 0, 0, 0),
            ["cone from below"] = (() => Cone(50, 120).Body, new(0, 2, 1), 2, 0, 260),
            ["cone with its seam on the outline"] = (() => Cone(50, 120).Body, new(-50, 240, 120), 1, 1, 260),
            ["sphere through its poles"] = (() => Sphere(80).Body, new(1, 0, 0), 1, 0, 160 * Math.PI),
            ["sphere through its poles, along the seam"] = (() => Sphere(80).Body, new(0, 1, 0), 1, 1, 160 * Math.PI),
            ["sphere just beside its poles"] = (() => Sphere(80).Body, new(1, 0, 1.2e-4), 1, 0, 160 * Math.PI),
            ["sphere along its axis"] = (() => Sphere(80).Body, new(0, 0, 1), 1, 0, 160 * Math.PI),
            ["ring from above"] = (() => Torus(200, 30).Body, new(0, 0, -1), 1, 1, 800 * Math.PI),
            ["ring from the side, where its outlines cross"] = (() => Torus(200, 30).Body, new(-1, 0, 0), 8, 0, 920 * Math.PI),
            ["pierced cylinder, through the hole"] = (() => Pierced().Body, new(0, 1, 0), 2, 1, 400 + 2 * 120),
            ["ridge inside a face"] = (() => Folded().Body, new(1, 0, -.3), 1, 0, 300),
            ["two halves that meet on the outline"] = (Halves, new(0, 1, 0), 0, 2, 400),
            ["two halves that meet inside"] = (Halves, new(1, 0, 0), 2, 0, 400),
            ["rounded corner beside a wall, from above"] = (() => Strips(Bend(Level(-60, 0)), Bend(Quarter(0, -20, 20, 90)), Bend(Upright(20, -20, -70))), new(0, 0, -1), 0, 1, 100),
            ["the same in one face"] = (() => Patch(Bend(Level(-60, 0), Quarter(0, -20, 20, 90), Upright(20, -20, -70))), new(0, 0, -1), 1, 0, 100),
            ["a step with two round corners in one face"] = (() => Patch(Bend(Level(-60, 0), Quarter(0, -20, 20, 90), Upright(20, -20, -70), Quarter(40, -70, 20, 180), Level(40, 90, -90))), new(0, 0, -1), 2, 0, 200),
            ["a bend that turns back"] = (() => Patch(Bend(Level(-60, 0), Quarter(0, -20, 20, 90), Quarter(0, -20, 20, 0))), new(0, 0, -1), 1, 0, 100),
            ["a bend that turns back along a wall"] = (() => Patch(Bend(Level(-60, 0), Quarter(0, -20, 20, 90), Upright(20, -20, -70), Quarter(0, -70, 20, 0))), new(0, 0, -1), 2, 0, 200),
            ["a sheet that stands upright in one line and goes on"] = (() => Patch(Extruded(3, Ends(0, 3), (-10, -20), (10, -20d / 3), (-10, 20d / 3), (10, 20))), new(0, 0, -1), 0, 0, 0),
            ["a wall from above"] = (() => Patch(Extruded(2, Ends(0, 2), (0, 0), (0, 10), (0, 40))), new(0, 0, -1), 0, 0, 0),
        };

        public static TheoryData<string> KnownNames() => [.. Known.Keys];

        [Theory, MemberData(nameof(KnownNames))]
        public void KnownOutlinesComeOutWhole(string name)
        {
            var (make, view, folds, edges, length) = Known[name]; var (outline, lines) = Outlined(make(), view);
            Assert.True((folds, edges) == (outline.Folds.Length, outline.Edges.Length), $"{name}: {outline.Folds.Length} {outline.Edges.Length}: {string.Join("; ", outline.Folds.Select(f => $"{f.Curve.Degree} {f.Curve.Count} {f.Curve.Knots[^1]:0.####} {string.Join(" ", f.Curve.Points[..3].Concat(f.Curve.Points[^4..^1]).Select(x => x.ToString("0.#####")))}"))}");
            Assert.InRange(lines.Sum(l => l.Zip(l.Skip(1), (a, b) => Long(b - a)).Sum()), length * .999, length * 1.0001); // what is straight in the drawing has only points
            Assert.All(outline.Folds, f => Assert.True(f.Curve is { Degree: 1 } or { Count: < 90 }));
            // Straight where the truth is.
            if (!name.StartsWith("sphere") && !name.StartsWith("ring")) Assert.All(outline.Folds, f => Assert.Equal((1, 2), (f.Curve.Degree, f.Curve.Count)));
        }

        /// <summary>Whether the outline is on the edge or just beside it, it is there once.</summary>
        [Fact]
        public void AnOutlineNearAnEdgeIsThereOnce()
        {
            foreach (var body in new[] { Halves(), Cylinder(50, 200).Body with { Faces = [Cylinder(50, 200).Body.Faces[0]] } })
                foreach (var off in (double[])[0, 1e-13, 1e-10, 1e-8, 9e-7, 1.1e-6, 1e-5, 1e-3, .1])
                    foreach (var side in (double[])[off, -off])
                    {
                        var (outline, lines) = Outlined(body, new(side, 1, 0)); var found = outline.Edges.Count(e => Math.Abs(lines[outline.Folds.Length + Array.IndexOf(outline.Edges, e)][0].Z - lines[outline.Folds.Length + Array.IndexOf(outline.Edges, e)][^1].Z) > 1);
                        Assert.Equal(2, outline.Folds.Length + found);
                    }
        }

        /// <summary>The outline runs just beside a corner of the triangles on the edge, and crosses one of their sides almost in the place where it ends.</summary>
        [Fact]
        public void AnOutlineEndsOnTheEdge()
        {
            var body = Cylinder(50, 5).Body; var mesh = Meshed(body, 1)[0].Faces[0];
            for (var i = 0; i < mesh.Trims[1]; i += 5)
                foreach (var off in (double[])[1e-8, -1e-8, 3e-7, -3e-7, 1e-6, -1e-6, 1e-5, -1e-5])
                    Assert.All(Outlined(body, new(off * mesh.Points[3 * i] - mesh.Points[3 * i + 1], off * mesh.Points[3 * i + 1] + mesh.Points[3 * i], 0)).Outline.Folds, f => Assert.Equal(5, Math.Abs(f.Curve.Points[6] - f.Curve.Points[2]), 1e-9));
        }

        /// <summary>The edges are beside the surface here, and with them the corners of the triangles and the ends of the outline. It goes through each of those corners once.</summary>
        [Fact]
        public void AnOutlineStaysOnTheSurfaceBesideLooseEdges()
        {
            var body = LooseCylinder(1.0004, 0); var mesh = Meshed(body, 1)[0].Faces[0];
            for (var i = 0; i < mesh.Trims[^1]; i++) Assert.All(Outlined(body, new(-mesh.Points[3 * i + 1], mesh.Points[3 * i], 0), near: 2 * Near).Outline.Folds, f => Assert.Equal(1, f.Curve.Degree));
        }

        /// <summary>At a crease inside a face the outline breaks off, goes along the crease and on from there.</summary>
        [Theory] [InlineData(120, .5)] [InlineData(50.02, .5)] [InlineData(50.05, .5)] [InlineData(50.2, .5)] [InlineData(50.0001, 2)] [InlineData(20, -1)]
        public void AnOutlineFollowsACrease(double r, double along)
        {
            (double X, double Y, double W)[] half = Corners[..5];
            var pipe = new SurfaceData(2, 1, 5, 3, [0, 0, 1, 1, 2, 2], [0, 1, 2], [.. half.SelectMany(c => new[] { (50d, 0d), (50, 100), (r, 200) }.SelectMany(p => new[] { p.Item1 * c.X * c.W, p.Item2 * c.W, p.Item1 * c.Y * c.W, c.W }))]);
            foreach (var s in new[] { pipe, Swapped(pipe) })
            {
                var (outline, _) = Outlined(Patch(s), new(.3, along, -1)); Assert.InRange(outline.Folds.Length, 1, 3); // a line on both sides, and an arc in between
                Assert.All(outline.Folds, f => Assert.InRange(f.Curve.Degree, 1, 2));
            }
        }

        [Theory] [InlineData(0)] [InlineData(1e-9)] [InlineData(1e-5)] [InlineData(-1e-3)] [InlineData(.05)]
        public void OutlinesMayCross(double tilt)
        {
            // z = x³ / 3 - x y², seen along x: its outlines are y = x and y = -x.
            double[] x = [-1, -1 / 3d, 1 / 3d, 1], cube = [-1, 1, -1, 1], y = [-1, 0, 1], square = [1, -1, 1];
            var body = Patch(new(3, 2, 4, 3, Ends(0, 3), Ends(0, 2), [.. Enumerable.Range(0, 12).SelectMany(i => new[] { 100 * x[i / 3], 100 * y[i % 3], 40 * (cube[i / 3] / 3 - x[i / 3] * square[i % 3]), 1 })]));
            Assert.InRange(Outlined(body, new(1, 0, tilt)).Outline.Folds.Length, 2, 4); // one that goes from one to the other turns back in the drawing
        }

        [Theory] [InlineData(330, 110, .3, 20)] [InlineData(60, 5, 2, 70)] [InlineData(700, 40, .001, 5)]
        public void ATiltedRingHasTwoOutlines(double big, double r, double tilt, double tilt1)
        {
            var ring = Torus(big, r).Body;
            foreach (var angle in new[] { tilt, tilt1 })
            {
                var (s, c) = Math.SinCos(angle * Math.PI / 180);
                foreach (var view in new Vector3[] { new(0, s, c), new(s * .8, s * .6, -c), new(0, c, s), new(c * .6, -c * .8, s) }) Outlined(ring, view, near: angle < .01 ? Tolerance : Near);
            }
        }

        /// <summary>Every outline that stands out by more than the triangles can miss is found.</summary>
        [Theory] [InlineData(1)] [InlineData(2)] [InlineData(3)]
        public void OutlinesOfBentSheetsAreTrueAndComplete(int seed)
        {
            var random = new Random(seed); var all = 0;
            for (var i = 0; i < 60; i++)
            {
                var line = Bent(random, out var knots); var body = Patch(Extruded(3, knots, line)); if (BodyMesher.Mesh([body], Tolerance, new())[0].Failure is not null) continue;
                foreach (var angle in (double[])[0, 180 * random.NextDouble(), 180 * random.NextDouble()])
                {
                    var (sin, cos) = Math.SinCos(angle * Math.PI / 180); var view = new Vector3(sin, 0, -cos);
                    var outline = Drawn(body, view); Assert.Empty(outline.Edges);
                    // From side to side it is a line. Another one goes around a corner in a strip that is narrower than the tolerance, and crosses that.
                    static bool IsWhole(CurveData c) => c is { Degree: 1, Count: 2 } && Math.Abs(c.Points[5] - c.Points[1]) > 100 - 1e-9;
                    foreach (var fold in outline.Folds) IsTrue(body, fold, view, IsWhole(fold.Curve) ? Near : Tolerance);
                    double[] found = [.. outline.Folds.Select(f => f.Curve).Where(IsWhole).Select(c => c.Points[0] * cos + c.Points[2] * sin)];
                    // How far each place of the sheet is to the right in the drawing, and where that turns.
                    double[] right = [.. Enumerable.Range(0, line.Length / 3).SelectMany(p => Enumerable.Range(0, 300).Select(k =>
                    {
                        double t = k / 300d, u = 1 - t, a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t; var q = line.AsSpan(3 * p, 4);
                        return (a * q[0].X + b * q[1].X + c * q[2].X + d * q[3].X) * cos + (a * q[0].Z + b * q[1].Z + c * q[2].Z + d * q[3].Z) * sin;
                    })), line[^1].X * cos + line[^1].Z * sin];
                    for (var k = 1; k < right.Length - 1; k++)
                        foreach (var side in (double[])[1, -1])
                        {
                            bool StandsOut(int step) { for (var j = k + step; j >= 0 && j < right.Length; j += step) { if (side * (right[j] - right[k]) > 0) return false; if (side * (right[k] - right[j]) > 1.1 * Tolerance) return true; } return false; }
                            if (!StandsOut(1) || !StandsOut(-1)) continue;
                            Assert.Contains(found, f => Math.Abs(f - right[k]) < 2 * Near); all++;
                        }
                }
            }
            Assert.True(all > 300, $"{all} outlines");
        }
    }

    public sealed class TracedCuts
    {
        [Theory, MemberData(nameof(Cases), MemberType = typeof(SurfaceMeshingTests))]
        public void CutsAreTrueAndComplete(string name, string place)
        {
            double scale = place == "in metres" ? .001 : 1; Vector3 by = place == "1 km away" ? new(6e5, -7e5, 4e5) : default; var body = Moved(Shapes[name]().Body, scale, by);
            var size = Math.Sqrt(Shapes[name]().Area) / 6;
            // The level through the saddles of the wavy patch cuts it in lines that cross, and the triangles join them there.
            foreach (var normal in place == "here" ? Directions : Directions[..6]) foreach (var at in (double[])[0, .03, -.3, .8])
                Cut(body, normal.Unit() * (at * size * scale) + by, normal, scale, name == "wavy patch" && at == 0 && normal.Z == -1 ? 2 : Near);
        }

    }

    public sealed class KnownCuts
    {
        /// <summary>Where a plane touches the inside of a ring, the cut crosses itself. Just beside that the triangles join its two parts.</summary>
        [Theory] [InlineData(0)] [InlineData(1e-7)] [InlineData(-1e-7)] [InlineData(1e-4)] [InlineData(-1e-4)] [InlineData(.01)] [InlineData(-.01)] [InlineData(1)] [InlineData(-1)]
        public void ACutMayCrossItself(double beside)
        {
            var ring = Torus(200, 30).Body; double x = 170 + beside, far = Math.Sqrt(230 * 230 - x * x), area = 0; const int n = 50_000;
            for (var i = 0; i < n; i++) { var y = far * (i + .5) / n; area += 4 * far / n * Math.Sqrt(Math.Max(0, 900 - Math.Pow(Hypot(x, y) - 200, 2))); }
            var isJoined = Math.Abs(beside) < Tolerance; var may = isJoined ? 5e-4 : 2e-4;
            foreach (var (sin, cos) in new[] { Math.SinCos(0), Math.SinCos(.3), Math.SinCos(Math.PI / 2) })
                Assert.InRange(Cut(ring, new(x * cos, x * sin, 0), new(cos, sin, 0), near: isJoined ? .3 : Near).Sum(r => r.Area), area * (1 - may), area * (1 + may));
        }

        /// <summary>An edge beside the surface crosses a plane in another place than the surface does. The cut goes there without a detour.</summary>
        [Theory] [InlineData(1, 2, 3, 0)] [InlineData(-2, 1, 3, 0)] [InlineData(1, 1, -4, .005)]
        public void ACutEndsOnLooseEdges(double x, double y, double z, double beside)
        {
            var body = LooseCylinder(1.0004, 0); var mesh = Meshed(body, 1)[0].Faces[0];
            for (var i = 0; i < mesh.Trims[^1]; i += 4)
            {
                Vector3 corner = new(mesh.Points[3 * i], mesh.Points[3 * i + 1], mesh.Points[3 * i + 2]);
                // Where the plane is almost along the edge, it can cut off less than a corner notices.
                if (Math.Abs(corner.X * y - corner.Y * x) > 25) Assert.All(Cut(body, corner + new Vector3(0, 0, beside), new(x, y, z), near: .03).SelectMany(r => r.Loops).SelectMany(l => l.Runs), r => Assert.InRange(r.Curves.Sum(c => c.Count) / 3, 0, 20));
            }
        }

        /// <summary>So far from their place on the surface that the triangles stay there. The plane goes between the two, so a corner is on one side and its edge on the other.</summary>
        [Theory] [InlineData(1, 2, 3)] [InlineData(-2, 1, 3)] [InlineData(1, 1, -1)]
        public void ACutEndsOnEdgesFarFromTheirPlace(double x, double y, double z)
        {
            // Its wall goes on for 10 mm beyond both ends, as that of a cylinder that was cut off.
            var body = LooseCylinder(1, .09); var wall = body.Faces[0].Surface;
            body = body with { Faces = [body.Faces[0] with { Surface = wall with { KnotsV = [-.05, 1.05], Points = [.. wall.Points.Select((p, i) => i % 4 == 2 ? p + (i % 8 < 4 ? -10 : 10) * wall.Points[i + 1] : p)] } }, .. body.Faces[1..]] };
            foreach (var edge in new[] { 0, 2 })
            {
                var points = Meshed(body, 1)[0].Edges[edge].Points;
                for (var i = 9; i < points.Length - 9; i += 9)
                    if (Math.Abs(points[i] * y - points[i + 1] * x) > 25) Cut(body, new(points[i], points[i + 1], points[i + 2] - .045), new(x, y, z), near: .2);
            }
        }

        /// <summary>The plane is almost along the cylinder and goes through a corner. Close to that another part of the cut ends, or the cut leaves the face for a bit.</summary>
        [Theory] [InlineData(48, 52, 1e-4, 4.3e-6)] [InlineData(30, 1090, .016, .0245)]
        public void ACutMayEndInACorner(double r, double length, double around, double along)
        {
            var body = Cylinder(r, length).Body;
            foreach (var z in (double[])[0, length]) foreach (var a in (double[])[around, -around]) foreach (var b in (double[])[along, -along]) Cut(body, new(r, 0, z), new(1, a, b));
        }

        /// <summary>Metres long and a few millimetres wide. From one side of the triangles to the next it is much further than once around.</summary>
        [Theory] [InlineData(20, 11800)] [InlineData(3, 9000)]
        public void ACutFollowsALongPipe(double r, double length)
        {
            var body = Cylinder(r, length).Body;
            foreach (var (start, end) in new[] { (-.38, -.03), (-.9, .9), (.2, .7), (-.99, -.5) }) Cut(body, new(start * r, 0, 0), new(1, .0005, (start - end) * r / length));
            // Once around, from the seam to the seam. That lies beside the far end of the curve, where it turns around.
            foreach (var side in new[] { -3, -.7, -.1, .1, .7, 3 }) Cut(body, new(r, 0, .5 * length), new(1, 10 * side * r / length, 10 * r / length));
        }
    }

    // Parts of these checks.

    /// <param name="Face">For a fold.</param>
    /// <param name="Edge">For a stretch of an edge where the body turns from the viewer.</param>
    private sealed record DrawnLine(int Face, int Edge, CurveData Curve, double From, double To) { internal Vector3[] Places() => SurfaceMeshingTests.Places(Curve, From, To); }
    private sealed record Drawing(DrawnLine[] Folds, DrawnLine[] Edges);

    /// <summary>The outline in a drawing, in the space of the body. What the drawing has as points is straight from one to the next.</summary>
    private static Drawing Drawn(BodyData body, Vector3 view, double scale = 1)
    {
        Vector3 z = view.Unit() * -1, x = (Math.Abs(z.Z) > .9 ? new Vector3(1, 0, 0) : new(0, 0, 1)).Cross(z).Unit(), y = z.Cross(x); const double Far = double.PositiveInfinity;
        var shape = ShapeOf.GetValue(body, b => ObjectShape.Of(b, Meshed(b, scale)[0], .0175)); var drawn = new DrawnView(new(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0), Far, -Far, -Far, -Far, Far, Far, Near * scale, Tolerance * scale, Tolerance * scale, true);
        var all = KeptDrawing.Draw([new(shape, Affine.Identity)], drawn, null, 1).Objects[0].InView!.Strokes.Where(s => s.Role is StrokeRole.Fold or StrokeRole.Outline).Select(s =>
        {
            if (s.Curve is { } c) return new DrawnLine(s.FaceA, s.Edge, c, s.At![0], s.At[^1]);
            double[] points = [.. s.Points.Chunk(3).Select(p => x * p[0] + y * p[1] + z * p[2]).SelectMany(p => new[] { p.X, p.Y, p.Z, 1 })]; return new DrawnLine(s.FaceA, s.Edge, new(3, 1, [.. Enumerable.Range(0, points.Length / 4).Select(i => (double)i)], points), 0, points.Length / 4 - 1);
        }).ToLookup(l => l.Edge < 0);
        return new([.. all[true]], [.. all[false]]);
    }

    /// <summary>Takes the outline of a body and checks everything that holds for any.</summary>
    /// <param name="near">More than usual where two outlines come so close that the triangles join them. Then the curve goes from one to the other.</param>
    private static (Drawing Outline, Vector3[][] Lines) Outlined(BodyData body, Vector3 view, double scale = 1, double near = Near)
    {
        var meshes = Meshed(body, scale); var d = view.Unit(); var outline = Drawn(body, view, scale);
        foreach (var fold in outline.Folds) IsTrue(body, fold, view, near * scale, scale);
        Vector3[][] lines = [.. outline.Folds.Concat(outline.Edges).Select(l => l.Places())];
        Vector3 Flat(Vector3 p) => p - d * p.Dot(d); var drawn = lines.Select(l => new Way([.. l.Select(Flat)])).ToArray();
        for (var f = 0; f < body.Faces.Length; f++)
        {
            if (meshes[0].Faces[f].Parameters.Length == 0) continue;
            Way[] own = [.. drawn.Where((_, i) => i < outline.Folds.Length ? outline.Folds[i].Face == f : body.Faces[f].Loops.Any(l => l.Any(t => t.Edge == outline.Edges[i - outline.Folds.Length].Edge)))];
            foreach (var p in Exact(body.Faces[f], scale).Outline(V(d)))
            {
                var far = own.Select(l => l.From(Flat(new(p.X, p.Y, p.Z)))).DefaultIfEmpty(double.PositiveInfinity).Min();
                Assert.True(far <= 1.01 * near * scale, $"{view}: {p} on face {f} is {far / scale} from any line");
            }
        }
        // The outline of a solid is made of closed loops. What runs along the view is only a place in the drawing.
        if (Check.Closed(body))
        {
            Vector3[] ends = [.. lines.SelectMany(l => new[] { Flat(l[0]), Flat(l[^1]) })];
            foreach (var end in ends) Assert.True(ends.Count(e => Long(e - end) <= 3 * Near * scale) % 2 == 0, $"{view}: a loose end at {end}");
        }
        return (outline, lines);
    }

    private static void IsTrue(BodyData body, DrawnLine fold, Vector3 view, double near, double scale = 1)
    {
        // Points stand for a curve that is straight in the drawing. They lie on it, and a fifth of the tolerance of the triangles beside it in between.
        if (fold.Curve is { Degree: 1, Count: > 2 }) near = Math.Max(near, .2 * Tolerance * scale);
        var (off, beside) = Exact(body.Faces[fold.Face], scale).Follows(fold.Curve, V(view.Unit()));
        Assert.True(off <= 1.01 * near && beside <= 1.01 * near, $"{view}: a fold of face {fold.Face} is {off} off the surface and {beside} beside the outline");
    }

    /// <summary>Cuts as a drawing does and checks everything that holds for any curve.</summary>
    /// <param name="near">More than usual where two curves come so close that the triangles join them.</param>
    private static CutRegion[] Cut(BodyData body, Vector3 origin, Vector3 normal, double scale = 1, double near = Near)
    {
        Vector3 n = normal.Unit(), x = (Math.Abs(n.Z) > .9 ? new Vector3(1, 0, 0) : new(0, 0, 1)).Cross(n).Unit(), y = n.Cross(x); const double Far = double.PositiveInfinity; double tolerance = Tolerance * scale; near *= 1.01 * scale;
        var view = new DrawnView(new(x.X, x.Y, x.Z, -x.Dot(origin), y.X, y.Y, y.Z, -y.Dot(origin), n.X, n.Y, n.Z, -n.Dot(origin)), 0, -Far, -Far, -Far, Far, Far, tolerance, tolerance, 2.5 * tolerance, true, CutOnly: true);
        var item = KeptDrawing.Draw([new(ShapeOf.GetValue(body, b => ObjectShape.Of(b, Meshed(b, scale)[0], .0175)), Affine.Identity)], view, null, 1).Objects[0]; var regions = item.InView?.Regions ?? [];
        if (regions.Length == 0) { double[] heights = [.. item.Shape.Points.Chunk(3).Select(p => (new Vector3(p[0], p[1], p[2]) - origin).Dot(n))]; Assert.True(heights.Min() >= -tolerance || heights.Max() <= tolerance, $"{normal} at {origin}: nothing is cut"); return []; }
        ShapeCutTests.CheckCurves(item, view, 2 * tolerance, near);
        var lines = regions.SelectMany(r => r.Loops).SelectMany(l => l.Runs, (l, r) => (Loop: l, Run: r)).ToLookup(r => r.Loop.Faces[r.Run.From], r => new Way(r.Run.Curves.Length > 0 ? [.. r.Run.Curves.SelectMany(c => Places(c, c.Knots[0], c.Knots[^1]))]
            : [.. Enumerable.Range(r.Run.From, r.Run.To - r.Run.From + 1).Select(i => 2 * i % r.Loop.Points.Length).Select(i => origin + x * r.Loop.Points[i] + y * r.Loop.Points[i + 1])]));
        foreach (var loop in regions.SelectMany(r => r.Loops)) foreach (var run in loop.Runs) foreach (var curve in run.Curves)
            Assert.True(Exact(body.Faces[loop.Faces[run.From]], scale).Follows(curve).Off is var off && off <= near, $"{normal} at {origin}: a curve is {off / scale} beside face {loop.Faces[run.From]}");
        for (var f = 0; f < body.Faces.Length; f++)
            foreach (var p in Exact(body.Faces[f], scale).Cut(V(origin), V(n)))
            {
                var far = lines[f].Select(l => l.From(new(p.X, p.Y, p.Z))).DefaultIfEmpty(double.PositiveInfinity).Min();
                Assert.True(far <= near, $"{normal} at {origin}: {p} on face {f} is {far / scale} from any curve");
            }
        return regions;
    }

    private static readonly ConditionalWeakTable<BodyData, BodyMesh[]> MeshOf = [];
    private static readonly ConditionalWeakTable<BodyData, ObjectShape> ShapeOf = [];
    private static readonly ConditionalWeakTable<FaceData, Check.Surface> SurfaceOf = [];

    /// <summary>The triangles of a body, made once for all directions.</summary>
    private static BodyMesh[] Meshed(BodyData body, double scale) { var meshes = MeshOf.GetValue(body, b => BodyMesher.Mesh([b], Tolerance * scale, new())); Assert.Null(meshes[0].Failure); return meshes; }
    private static Check.Surface Exact(FaceData face, double scale) => SurfaceOf.GetValue(face, f => new(f, Near * scale));

    private static Check.V3 V(Vector3 p) => new(p.X, p.Y, p.Z);

    private static Vector3 At(CurveData c, double t)
    {
        var s = Span(c.Knots, c.Degree, t); Span<double> d = stackalloc double[4 * (c.Degree + 1)];
        c.Points.AsSpan(4 * (s - c.Degree + 1), d.Length).CopyTo(d); Blend(c.Knots, c.Degree, s, t, d);
        return new(d[^4] / d[^1], d[^3] / d[^1], d[^2] / d[^1]);
    }

    /// <summary>Places along a part of a curve, so close that lines between them will do.</summary>
    internal static Vector3[] Places(CurveData c, double from, double to)
    {
        double[] at = [from, .. c.Knots.Distinct().Where(k => k > from && k < to), to]; var parts = c.Degree == 1 ? 1 : 100;
        return [At(c, from), .. Enumerable.Range(1, at.Length - 1).SelectMany(i => Enumerable.Range(1, parts).Select(k => At(c, at[i - 1] + (at[i] - at[i - 1]) * k / parts)))];
    }

    /// <summary>Straight from place to place.</summary>
    internal sealed class Way(Vector3[] places)
    {
        private readonly double _longest = places.Zip(places.Skip(1), (a, b) => Long(b - a)).Max();

        /// <summary>The distance from a point.</summary>
        internal double From(Vector3 p)
        {
            var least = double.MaxValue;
            for (var i = 1; i < places.Length;)
            {
                Vector3 d = places[i] - places[i - 1], o = p - places[i - 1]; var square = d.Dot(d); var far = Long(o - d * (square > 0 ? Math.Clamp(o.Dot(d) / square, 0, 1) : 0));
                // The way has to go this far before it can be closer than it has been.
                least = Math.Min(least, far); i += Math.Max(1, (int)Math.Min(places.Length, (far - least) / _longest));
            }
            return least;
        }
    }

    /// <summary>A cylinder with its edges beside their place: wider by a factor, and higher.</summary>
    private static BodyData LooseCylinder(double by, double up) => Cylinder(50, 200).Body is var body ? body with { Edges = [.. body.Edges.Select(e => e with { Curve = e.Curve with { Points = [.. e.Curve.Points.Select((p, i) => i % 4 < 2 ? by * p : i % 4 == 2 ? p + up * e.Curve.Points[i + 1] : p)] } })] } : body;

    /// <summary>A round wall in two halves. Both their joints are on the x axis.</summary>
    private static BodyData Halves()
    {
        var whole = Turned((50, 0, 1), (50, 200, 1), [0, 1], 1);
        SurfaceData a = new(2, 1, 5, 2, [0, 0, 1, 1, 2, 2], [0, 1], whole.Points[..40]), b = new(2, 1, 5, 2, [2, 2, 3, 3, 4, 4], [0, 1], whole.Points[32..]);
        CurveData End(SurfaceData s, int v) => new(3, 2, s.KnotsU, [.. Enumerable.Range(0, 5).SelectMany(u => s.Points.Skip(4 * (2 * u + v)).Take(4))]);
        return new([Edge(Row(a, 0)), Edge(Row(a, 4)), Edge(End(a, 0)), Edge(End(a, 1)), Edge(End(b, 0)), Edge(End(b, 1))],
        [
            new(a, [[Trim(0, 0, 2, 0, 2), Trim(2, 0, 2, 1, 1), Trim(2, 1, 0, 1, 3, true), Trim(0, 1, 0, 0, 0, true)]]),
            new(b, [[Trim(2, 0, 4, 0, 4), Trim(4, 0, 4, 1, 0), Trim(4, 1, 2, 1, 5, true), Trim(2, 1, 2, 0, 1, true)]]),
        ]);
    }

    /// <summary>Strips side by side, each joined to the next.</summary>
    private static BodyData Strips(params SurfaceData[] strips)
    {
        List<EdgeData> edges = [Edge(Row(strips[0], 0)), .. strips.Select(s => Edge(Row(s, s.CountU - 1)))]; var faces = new List<FaceData>();
        foreach (var s in strips)
        {
            int i = faces.Count, end = edges.Count; double u0 = s.KnotsU[0], u1 = s.KnotsU[^1];
            for (var v = 0; v < 2; v++) edges.Add(Edge(new(3, s.DegreeU, s.KnotsU, [.. Enumerable.Range(0, s.CountU).SelectMany(u => s.Points.Skip(4 * (2 * u + v)).Take(4))])));
            faces.Add(new(s, [[Trim(u0, 0, u1, 0, end), Trim(u1, 0, u1, 1, i + 1), Trim(u1, 1, u0, 1, end + 1, true), Trim(u0, 1, u0, 0, i, true)]]));
        }
        return new([.. edges], [.. faces]);
    }

    // A line of (x, z) points with weights. Each part has three, and starts where the one before it ends.
    private static (double X, double Z, double W)[] Level(double x, double x1, double z = 0) => [(x, z, 1), ((x + x1) / 2, z, 1), (x1, z, 1)];
    private static (double X, double Z, double W)[] Upright(double x, double z, double z1) => [(x, z, 1), (x, (z + z1) / 2, 1), (x, z1, 1)];
    /// <summary>A quarter of a circle, clockwise from this angle.</summary>
    private static (double X, double Z, double W)[] Quarter(double x, double z, double r, double from) =>
        [.. new[] { (0, 1, 1), (45, Math.Sqrt(2), Half), (90, 1, 1) }.Select(p => { var (s, c) = Math.SinCos((from - p.Item1) * Math.PI / 180); return (x + r * p.Item2 * c, z + r * p.Item2 * s, p.Item3); })];
    private static SurfaceData Bend(params (double X, double Z, double W)[][] parts) => new(2, 1, 2 * parts.Length + 1, 2, [.. Enumerable.Range(0, parts.Length + 1).SelectMany(i => new double[] { i, i })], [0, 1],
        [.. parts.SelectMany((part, i) => i == 0 ? part : part[1..]).SelectMany(p => new[] { p.X * p.W, 0, p.Z * p.W, p.W, p.X * p.W, 100 * p.W, p.Z * p.W, p.W })]);

    private static SurfaceData Swapped(SurfaceData s) => new(s.DegreeV, s.DegreeU, s.CountV, s.CountU, s.KnotsV, s.KnotsU, [.. Enumerable.Range(0, s.CountV).SelectMany(v => Enumerable.Range(0, s.CountU).SelectMany(u => s.Points.Skip(4 * (u * s.CountV + v)).Take(4)))]);
}
