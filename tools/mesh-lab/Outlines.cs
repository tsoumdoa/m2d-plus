using System.Diagnostics;
using System.Globalization;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>Compares the outlines in our drawing with Rhino's, both ways, and both with the exact surfaces.</summary>
internal static class Outlines
{
    private const double Near = .2; // mm

    private readonly record struct P2(double X, double Y)
    {
        public static P2 operator +(P2 a, P2 b) => new(a.X + b.X, a.Y + b.Y);
        public static P2 operator -(P2 a, P2 b) => new(a.X - b.X, a.Y - b.Y);
        public static P2 operator *(P2 a, double s) => new(a.X * s, a.Y * s);
        public static double Dot(P2 a, P2 b) => a.X * b.X + a.Y * b.Y;
        public double Length => Math.Sqrt(Dot(this, this));
    }

    /// <summary>A straight piece of a line in the drawing, in millimetres.</summary>
    private readonly record struct Piece(P2 A, P2 B);

    private sealed record Drawn(string What, List<Piece> Pieces);

    /// <summary>A line of our drawing where a body turns from the viewer.</summary>
    /// <param name="Edge">The edge it runs along, or -1 for one in the middle of a face.</param>
    private sealed record Line(int Face, int Edge, CurveData Curve, double From, double To);

    private static string Text(FormattableString s) => FormattableString.Invariant(s);

    /// <param name="tolerance">How far a curve may be from the true one.</param>
    /// <param name="coarse">The same for the triangles.</param>
    internal static void Run(string path, BodyData[] bodies, BodyMesh[] meshes, double scale, double tolerance, double coarse, ParallelOptions options, string? only, int runs)
    {
        int[] good = [.. Enumerable.Range(0, bodies.Length).Where(b => meshes[b].Failure is null)]; var shapes = new PlacedShape[good.Length];
        Parallel.For(0, good.Length, options, i => shapes[i] = new(ObjectShape.Of(bodies[good[i]], meshes[good[i]], Math.PI / 180), Affine.Identity));
        foreach (var view in OutlineFile.Read(path).Views)
        {
            if (only is not null && only != view.Name) continue;
            var d = view.Direction; var size = Math.Sqrt(d.Sum(x => x * x)); var times = new List<double>();
            // Two directions square to the view.
            var (right, up) = Plane(d); const double All = double.PositiveInfinity;
            var drawn = new DrawnView(new(right[0], right[1], right[2], 0, up[0], up[1], up[2], 0, -d[0] / size, -d[1] / size, -d[2] / size, 0), All, -All, -All, -All, All, All, .1 / scale, coarse, .1 / scale, true); KeptDrawing drawing = null!;
            for (var run = 0; run < runs; run++) { var clock = Stopwatch.StartNew(); drawing = KeptDrawing.Draw(shapes, drawn, null, options.MaxDegreeOfParallelism); times.Add(clock.Elapsed.TotalSeconds); }
            var outlines = new Line[]?[bodies.Length]; for (var i = 0; i < good.Length; i++) outlines[good[i]] = [.. (drawing.Objects[i].InView?.Strokes ?? []).Where(s => s.Role is StrokeRole.Fold or StrokeRole.Outline).Select(Own)];
            // Points are straight from one to the next.
            Line Own(Stroke s)
            {
                if (s.Curve is { } c) return new(s.FaceA, s.Edge, c, s.At![0], s.At[^1]);
                var q = new double[s.Points.Length / 3 * 4]; for (int i = 0, k = 0; k < q.Length; i += 3, k += 4) { for (var x = 0; x < 3; x++) q[k + x] = right[x] * s.Points[i] + up[x] * s.Points[i + 1] - d[x] / size * s.Points[i + 2]; q[k + 3] = 1; }
                return new(s.FaceA, s.Edge, new(3, 1, [.. Enumerable.Range(0, q.Length / 4).Select(i => (double)i)], q), 0, q.Length / 4 - 1);
            }
            var folds = outlines.SelectMany((o, b) => (o ?? []).Where(l => l.Edge < 0).Select(l => (Body: b, Fold: l))).ToArray();
            Console.WriteLine(Text($"{view.Name}: {folds.Length} folds ({folds.Count(f => f.Fold.Curve.Degree == 1)} straight, {folds.Count(f => f.Fold.Curve.Degree == 2)} round, {folds.Where(f => f.Fold.Curve.Degree == 3).Sum(f => f.Fold.Curve.Count)} points in the others), {outlines.Sum(o => o?.Count(l => l.Edge >= 0) ?? 0)} stretches of edges, the drawing with what is hidden in {string.Join(", ", times.Select(t => Text($"{t:F3}")))} s"));

            var results = new (double Rhino, double Ours, List<(string What, double Length, string Where)> Missing, List<(string, double, string)> Extra)[bodies.Length];
            P2 Flat(double x, double y, double z) => new P2(x * right[0] + y * right[1] + z * right[2], x * up[0] + y * up[1] + z * up[2]) * scale;
            List<Drawn> Mine(Line[] lines) => [.. lines.Select(l => new Drawn(l.Edge < 0 ? $"fold on face {l.Face}" : $"edge {l.Edge}", Pieces(l.Curve, l.From, l.To, Flat)))];
            static int Worst(IEnumerable<double> all) { var most = all.ToArray(); return most.Length == 0 ? 0 : Array.IndexOf(most, most.Max()); }
            Parallel.For(0, bodies.Length, options, b =>
            {
                if (outlines[b] is null) return;
                var theirs = view.Bodies[b].Select(l => new Drawn($"{l.Type} {l.Component} {l.Index}", Pieces(l.Curve, l.Curve.Knots[l.Curve.Degree - 1], l.Curve.Knots[l.Curve.Count - 1], Flat))).ToList();
                var mine = Mine(outlines[b]!);
                results[b] = (Length(theirs), Length(mine), Far(theirs, mine), Far(mine, theirs));
            });
            // The exact surfaces know who is right.
            var v3 = new Check.V3(d[0], d[1], d[2]) * (1 / Math.Sqrt(d.Sum(x => x * x))); var curves = folds.DistinctBy(f => f.Fold.Curve).ToArray();
            // An outline ends on the edge, and the edges of a model can lie beside its surfaces.
            var ends = new double[curves.Length]; var loose = new double[bodies.Length];
            var seen = new (double Off, double Beside)[curves.Length]; var left = new (double Far, int Count, int Face)[bodies.Length];
            Parallel.For(0, curves.Length, options, i =>
            {
                var exact = new Check.Surface(bodies[curves[i].Body].Faces[curves[i].Fold.Face], tolerance); var p = curves[i].Fold.Curve.Points; seen[i] = exact.Follows(curves[i].Fold.Curve, v3);
                foreach (var k in (int[])[0, p.Length - 4]) { exact.Search(new Check.V3(p[k], p[k + 1], p[k + 2]) * (1 / p[k + 3]), out var end); ends[i] = Math.Max(ends[i], end); }
            });
            for (var i = 0; i < curves.Length; i++) loose[curves[i].Body] = Math.Max(loose[curves[i].Body], ends[i]);
            Parallel.For(0, bodies.Length, options, b =>
            {
                if (outlines[b] is null) return;
                var mine = Mine(outlines[b]!).SelectMany(l => l.Pieces).ToArray();
                for (var f = 0; f < bodies[b].Faces.Length; f++) if (meshes[b].Faces[f].Parameters.Length > 0)
                    foreach (var p in new Check.Surface(bodies[b].Faces[f], tolerance).Outline(v3))
                    {
                        var q = Flat(p.X, p.Y, p.Z); var near = mine.Length == 0 ? double.PositiveInfinity : mine.Min(m => Distance(q, m.A, m.B)); left[b].Count++;
                        if (near > left[b].Far) (left[b].Far, left[b].Face) = (near, f);
                    }
            });
            int off = Worst(seen.Select(s => s.Off)), beside = Worst(seen.Select(s => s.Beside)), missing = Worst(left.Select(l => l.Far));
            if (curves.Length > 0) Console.WriteLine(Text($"  exact: folds are up to {seen[off].Off * scale:F4} mm from their surface (body {curves[off].Body} face {curves[off].Fold.Face}) and {seen[beside].Beside * scale:F4} mm from the true outline in the drawing (body {curves[beside].Body} face {curves[beside].Fold.Face}), {seen.Count(s => Math.Max(s.Off, s.Beside) > 1.01 * tolerance)} of them more than {tolerance * scale:0.###}, {seen.Where((s, i) => s.Off > ends[i] + 1.01 * tolerance || s.Beside > 1.01 * tolerance).Count()} of them more than that beyond the edges where they end"));
            Console.WriteLine(Text($"  exact: {left.Sum(l => l.Count)} places on true outlines, up to {left[missing].Far:F4} mm from ours in the drawing (body {missing} face {left[missing].Face}), {left.Count(l => l.Far > .01)} bodies with more than 0.01 ({left.Where((l, b) => l.Far > .01 + loose[b] * scale).Count()} more than that beyond their edges), {left.Count(l => l.Far > .1)} with more than 0.1"));
            foreach (var (name, total, far) in new[] { ("Rhino's", results.Sum(r => r.Rhino), results.Select(r => r.Missing).ToArray()), ("ours", results.Sum(r => r.Ours), results.Select(r => r.Extra).ToArray()) })
            {
                var all = far.SelectMany((f, b) => (f ?? []).Select(x => (Body: b, What: x.Item1, Length: x.Item2, Where: x.Item3))).OrderByDescending(x => x.Length).ToArray();
                Console.WriteLine(Text($"  {name}: {total / 1000:F3} m, {all.Sum(x => x.Length) / 1000:F4} m of it further than {Near} mm from the other, on {all.Select(x => x.Body).Distinct().Count()} bodies"));
                foreach (var x in all.Take(12)) Console.WriteLine(Text($"    body {x.Body} {x.What}: {x.Length:F2} mm {x.Where}"));
            }
        }
    }

    private static (double[], double[]) Plane(double[] d)
    {
        double[] Cross(double[] a, double[] b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
        double[] Unit(double[] a) { var length = Math.Sqrt(a.Sum(x => x * x)); return [.. a.Select(x => x / length)]; }
        var right = Unit(Cross(d, Math.Abs(d[2]) > .9 * Math.Sqrt(d.Sum(x => x * x)) ? [0, 1, 0] : [0, 0, 1]));
        return (right, Unit(Cross(right, d)));
    }

    /// <summary>A part of a curve as straight pieces, within a hundredth of a millimetre in the drawing.</summary>
    private static List<Piece> Pieces(CurveData c, double from, double to, Func<double, double, double, P2> flat)
    {
        var found = new List<Piece>(); var p = c.Degree; var d = new double[4 * (p + 1)];
        for (var s = p - 1; s < c.Count - 1; s++)
        {
            double a = Math.Max(from, c.Knots[s]), b = Math.Min(to, c.Knots[s + 1]);
            if (b > a) Halve(a, At(a), b, At(b), p == 1 ? 1 : 0);

            P2 At(double t)
            {
                Array.Copy(c.Points, 4 * (s - p + 1), d, 0, d.Length);
                for (var r = 1; r <= p; r++) for (var j = p; j >= r; j--)
                {
                    double lo = c.Knots[s - p + j], hi = c.Knots[s + j - r + 1], x = (t - lo) / (hi - lo);
                    for (var k = 0; k < 4; k++) d[4 * j + k] = (1 - x) * d[4 * j - 4 + k] + x * d[4 * j + k];
                }
                return flat(d[4 * p] / d[4 * p + 3], d[4 * p + 1] / d[4 * p + 3], d[4 * p + 2] / d[4 * p + 3]);
            }

            void Halve(double t0, P2 p0, double t1, P2 p1, int depth)
            {
                double quarter = (t1 - t0) / 4; var middle = At(t0 + 2 * quarter);
                if (depth > 0 && (depth > 24 || Distance(middle, p0, p1) < .005 && Distance(At(t0 + quarter), p0, p1) < .005 && Distance(At(t0 + 3 * quarter), p0, p1) < .005)) { found.Add(new(p0, p1)); return; }
                Halve(t0, p0, t0 + 2 * quarter, middle, depth + 1); Halve(t0 + 2 * quarter, middle, t1, p1, depth + 1);
            }
        }
        return found;
    }

    private static double Distance(P2 p, P2 a, P2 b) { P2 d = b - a; var square = P2.Dot(d, d); return (square > 0 ? a + d * Math.Clamp(P2.Dot(p - a, d) / square, 0, 1) - p : a - p).Length; }
    private static double Length(List<Drawn> lines) => lines.Sum(l => l.Pieces.Sum(p => (p.B - p.A).Length));

    /// <summary>What of these lines is too far from all the others.</summary>
    private static List<(string, double, string)> Far(List<Drawn> lines, List<Drawn> others)
    {
        var far = new List<(string, double, string)>(); var covered = new List<(double From, double To)>();
        var sorted = others.SelectMany(o => o.Pieces).OrderBy(p => Math.Min(p.A.X, p.B.X)).ToArray(); var lows = sorted.Select(p => Math.Min(p.A.X, p.B.X)).ToArray();
        // The furthest that any piece up to here reaches, to know where to begin.
        var reach = new double[sorted.Length]; for (var i = 0; i < reach.Length; i++) reach[i] = Math.Max(i > 0 ? reach[i - 1] : double.MinValue, Math.Max(sorted[i].A.X, sorted[i].B.X));
        foreach (var line in lines)
        {
            double sum = 0; var where = "";
            foreach (var (a, b) in line.Pieces)
            {
                var length = (b - a).Length; if (length == 0) continue;
                covered.Clear(); double low = Math.Min(a.X, b.X) - Near, high = Math.Max(a.X, b.X) + Near, bottom = Math.Min(a.Y, b.Y) - Near, top = Math.Max(a.Y, b.Y) + Near;
                var first = Array.BinarySearch(reach, low); if (first < 0) first = ~first; else while (first > 0 && reach[first - 1] == low) first--;
                for (var i = first; i < sorted.Length && lows[i] <= high; i++)
                {
                    var (c, e) = sorted[i];
                    if (Math.Max(c.X, e.X) < low || Math.Min(c.Y, e.Y) > top || Math.Max(c.Y, e.Y) < bottom) continue;
                    if (Close(a, (b - a) * (1 / length), length, c, e) is var (from, to) && to > from) covered.Add((from, to));
                }
                covered.Sort(); var at = 0d;
                foreach (var (from, to) in covered) { if (from > at) Add(at, from); at = Math.Max(at, to); }
                if (at < length) Add(at, length);

                void Add(double from, double to)
                {
                    if (to - from < 1e-6) return;
                    sum += to - from; var p = a + (b - a) * ((from + to) / 2 / length);
                    if (where == "") where = Text($"at {p.X:F2}, {p.Y:F2}");
                }
            }
            if (sum > .01) far.Add((line.What, sum, where));
        }
        return far;
    }

    /// <summary>The part of a straight piece that is near another one. Distances to a straight piece have one lowest place, so it is one part.</summary>
    private static (double From, double To) Close(P2 a, P2 along, double length, P2 c, P2 d)
    {
        double from = double.MaxValue, to = double.MinValue;
        void Disc(P2 m)
        {
            double at = P2.Dot(m - a, along), off = (a + along * at - m).Length;
            if (off > Near) return;
            var half = Math.Sqrt(Near * Near - off * off); from = Math.Min(from, at - half); to = Math.Max(to, at + half);
        }
        Disc(c); Disc(d);
        var e = d - c; var size = e.Length;
        if (size > 0)
        {
            // Within the strip along the other piece and between its ends.
            e *= 1 / size; var n = new P2(-e.Y, e.X); double lo = 0, hi = length; var any = true;
            void Slab(double start, double rate, double min, double max)
            {
                if (Math.Abs(rate) < 1e-12) { any &= start >= min && start <= max; return; }
                double x = (min - start) / rate, y = (max - start) / rate; lo = Math.Max(lo, Math.Min(x, y)); hi = Math.Min(hi, Math.Max(x, y));
            }
            Slab(P2.Dot(a - c, e), P2.Dot(along, e), 0, size); Slab(P2.Dot(a - c, n), P2.Dot(along, n), -Near, Near);
            if (any && hi >= lo) { from = Math.Min(from, lo); to = Math.Max(to, hi); }
        }
        return (Math.Max(from, 0), Math.Min(to, length));
    }
}
