using M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>
/// Looks at finished triangles without any code of the mesher: its own evaluation, its own search for the closest point of the
/// surface, its own area from the trims, and a count of the triangle sides that have no partner.
/// </summary>
internal static class Check
{
    /// <param name="Deviation">The furthest place on a triangle from the surface.</param>
    /// <param name="Corner">The furthest corner. Corners on an edge are where the model's edge is.</param>
    internal sealed record Face(int Body, int Index, int Triangles, double Deviation, double Corner, double Area, double TrueArea, double Around);

    internal static Face Look(BodyData body, int b, int f, FaceMesh mesh, double tolerance)
    {
        var face = body.Faces[f]; var s = new Surface(face, tolerance);
        int n = mesh.Points.Length / 3;
        var at = new (double U, double V)[n]; double corner = 0, worst = 0, area = 0;
        V3 P(int i) => new(mesh.Points[3 * i], mesh.Points[3 * i + 1], mesh.Points[3 * i + 2]);
        for (var i = 0; i < n; i++) { at[i] = s.Search(P(i), out var d); corner = Math.Max(corner, d); }
        for (var t = 0; t < mesh.Triangles.Length; t += 3)
        {
            int ia = mesh.Triangles[t], ib = mesh.Triangles[t + 1], ic = mesh.Triangles[t + 2];
            V3 a = P(ia), e1 = P(ib) - a, e2 = P(ic) - a;
            area += V3.Cross(e1, e2).Length / 2;
            for (var i = 0; i <= 4; i++)
                for (var j = 0; i + j <= 4; j++)
                {
                    if (i == 4 || j == 4 || i + j == 0) continue;
                    double x = i / 4d, y = j / 4d, z = 1 - x - y;
                    var p = a + e1 * x + e2 * y;
                    var d = s.Near(p, at[ia].U * z + at[ib].U * x + at[ic].U * y, at[ia].V * z + at[ib].V * x + at[ic].V * y, out _);
                    if (d > .5 * tolerance) d = Math.Min(d, Math.Min(s.Near(p, at[ia].U, at[ia].V, out _), Math.Min(s.Near(p, at[ib].U, at[ib].V, out _), s.Near(p, at[ic].U, at[ic].V, out _))));
                    if (d > tolerance) { s.Search(p, out var wide); d = Math.Min(d, wide); }
                    worst = Math.Max(worst, d);
                }
        }
        return new(b, f, mesh.Triangles.Length / 3, worst, corner, area, s.Area(out var around), around);
    }

    /// <summary>Both directions, with the trims: the furthest place of the true face from every triangle, and the furthest place on a triangle
    /// from the true face. Within the tolerance of the boundary nothing is missing or too much, because a chord may cut there.</summary>
    internal static (double Missing, double Extra) BothWays(FaceData face, FaceMesh mesh, double tolerance)
    {
        var s = new Surface(face, tolerance); var random = new Random(1); double missing = 0, extra = 0;
        V3 P(int i) => new(mesh.Points[3 * i], mesh.Points[3 * i + 1], mesh.Points[3 * i + 2]);
        var triangles = mesh.Triangles.Chunk(3).Select(t => (A: P(t[0]), B: P(t[1]), C: P(t[2]))).ToArray();
        foreach (var p in s.Inside(random, 60))
        {
            if (s.ToBoundary(p) <= tolerance) continue;
            var near = double.MaxValue;
            foreach (var (a, b, c) in triangles) { near = Math.Min(near, ToTriangle(p, a, b, c)); if (near < .1 * tolerance) break; }
            missing = Math.Max(missing, near);
        }
        for (var k = 0; k < Math.Min(120, 6 * triangles.Length); k++)
        {
            var (a, b, c) = triangles[triangles.Length <= 20 ? k / 2 % triangles.Length : random.Next(triangles.Length)];
            double x = random.NextDouble(), y = random.NextDouble(); if (x + y > 1) (x, y) = (1 - x, 1 - y);
            // Half of them close to a side, where a strip could be too much.
            if (k % 2 == 1) { x *= Math.Pow(10, -1 - 2 * random.NextDouble()); (a, b, c) = random.Next(3) switch { 0 => (a, b, c), 1 => (b, c, a), _ => (c, a, b) }; }
            extra = Math.Max(extra, s.Outside(a + (b - a) * x + (c - a) * y));
        }
        return (missing, extra);
    }

    /// <summary>Places along a curve, both ends of each piece included.</summary>
    internal static IEnumerable<V3> Places(CurveData c, int parts)
    {
        for (var s = c.Degree - 1; s < c.Count - 1; s++)
            for (var k = 0; k <= parts && c.Knots[s + 1] > c.Knots[s]; k++)
            {
                var d = c.Points[(4 * (s - c.Degree + 1))..(4 * (s + 2))]; var t = c.Knots[s] + (c.Knots[s + 1] - c.Knots[s]) * k / parts;
                for (var r = 1; r <= c.Degree; r++) for (var j = c.Degree; j >= r; j--)
                {
                    double low = c.Knots[s - c.Degree + j], high = c.Knots[s + j - r + 1], x = (t - low) / (high - low);
                    for (var i = 0; i < 4; i++) d[4 * j + i] = (1 - x) * d[4 * j - 4 + i] + x * d[4 * j + i];
                }
                yield return new V3(d[^4], d[^3], d[^2]) * (1 / d[^1]);
            }
    }

    private static double ToLine(V3 p, V3 a, V3 b)
    {
        V3 d = b - a, o = p - a; var square = V3.Dot(d, d);
        return square > 0 ? (o - d * Math.Clamp(V3.Dot(o, d) / square, 0, 1)).Length : o.Length;
    }

    private static double ToTriangle(V3 p, V3 a, V3 b, V3 c)
    {
        var n = V3.Cross(b - a, c - a); var size = n.Length;
        if (size > 0 && V3.Dot(V3.Cross(b - a, p - a), n) >= 0 && V3.Dot(V3.Cross(c - b, p - b), n) >= 0 && V3.Dot(V3.Cross(a - c, p - c), n) >= 0) return Math.Abs(V3.Dot(p - a, n)) / size;
        return Math.Min(ToLine(p, a, b), Math.Min(ToLine(p, b, c), ToLine(p, c, a)));
    }

    /// <summary>Every edge has exactly two trims.</summary>
    internal static bool Closed(BodyData body)
    {
        var uses = new int[body.Edges.Length];
        foreach (var face in body.Faces) foreach (var loop in face.Loops) foreach (var trim in loop) if (trim.Edge >= 0) uses[trim.Edge]++;
        return uses.All(u => u == 2);
    }

    /// <summary>How far the trims of a body are from their edges. A gap up to this size is in the model.</summary>
    internal static double Loose(BodyData body, double tolerance)
    {
        var edges = body.Edges.Select(e => new Surface(Ruled(e.Curve), tolerance)).ToArray(); var worst = 0d;
        foreach (var face in body.Faces)
        {
            var s = new Surface(face, tolerance);
            foreach (var loop in face.Loops) foreach (var trim in loop)
                if (trim.Edge >= 0) foreach (var p in s.Along(trim.Curve)) { edges[trim.Edge].Search(p, out var d); worst = Math.Max(worst, d); }
        }
        return worst;
    }

    /// <summary>A strip of almost no width along a curve, so that one search serves for curves and surfaces.</summary>
    private static FaceData Ruled(CurveData c)
    {
        var points = new double[8 * c.Count];
        for (var i = 0; i < c.Count; i++) for (var j = 0; j < 2; j++) for (var k = 0; k < 4; k++) points[8 * i + 4 * j + k] = c.Points[4 * i + k] + (k == 0 ? 1e-9 * j * c.Points[4 * i + 3] : 0);
        double a = c.Knots[c.Degree - 1], b = c.Knots[c.Count - 1];
        return new(new(c.Degree, 1, c.Count, 2, c.Knots, [0, 1], points), [[new(new(2, 1, [a, b], [a, 0, 1, b, 1, 1]), -1, false)]]);
    }

    /// <summary>Triangle sides that do not have a partner, and the widest gap beside them.</summary>
    internal static (int Sides, double Gap) Cracks(BodyMesh mesh)
    {
        var sides = new Dictionary<(V3, V3), int>();
        foreach (var face in mesh.Faces)
            for (var t = 0; t < face.Triangles.Length; t += 3)
                for (var k = 0; k < 3; k++)
                {
                    V3 P(int c) { var i = 3 * face.Triangles[t + c % 3]; return new(face.Points[i], face.Points[i + 1], face.Points[i + 2]); }
                    V3 a = P(k), b = P(k + 1);
                    var key = a.CompareTo(b) < 0 ? (a, b) : (b, a);
                    sides[key] = sides.GetValueOrDefault(key) + 1;
                }
        var open = sides.Where(s => s.Value % 2 == 1).Select(s => s.Key).ToArray();
        var gap = 0d;
        if (open.Length > 12000) return (open.Length, double.PositiveInfinity);
        for (var i = 0; i < open.Length; i++)
            for (var k = 1; k < 4; k++)
            {
                var p = open[i].Item1 + (open[i].Item2 - open[i].Item1) * (k / 4d); var near = double.MaxValue;
                for (var j = 0; j < open.Length; j++)
                {
                    if (j == i) continue;
                    V3 d = open[j].Item2 - open[j].Item1, o = p - open[j].Item1;
                    near = Math.Min(near, (o - d * Math.Clamp(V3.Dot(o, d) / V3.Dot(d, d), 0, 1)).Length);
                }
                gap = Math.Max(gap, near);
            }
        return (open.Length, gap);
    }

    internal readonly record struct V3(double X, double Y, double Z) : IComparable<V3>
    {
        public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static V3 operator *(V3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
        public static double Dot(V3 a, V3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        public static V3 Cross(V3 a, V3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        public double Length => Math.Sqrt(Dot(this, this));
        public int CompareTo(V3 o) => (X, Y, Z).CompareTo((o.X, o.Y, o.Z));
    }

    /// <summary>The exact surface of one face. For one thread.</summary>
    internal sealed class Surface
    {
        private readonly SurfaceData _s; private readonly FaceData _face;
        private readonly double _u0, _u1, _v0, _v1, _tolerance; // the part inside the trims
        private readonly bool _isRoundU, _isRoundV; // it ends where it starts
        private readonly (double U, double V, V3 P)[] _seeds;
        private readonly double[] _us, _vs;
        private List<(double U, double V, double U1, double V1, V3 P, V3 P1)>? _sides; // the trims as straight pieces
        private readonly double[] _row, _slope, _four = new double[4], _four1 = new double[4], _scratch;

        internal Surface(FaceData face, double tolerance)
        {
            _face = face; _s = face.Surface; _tolerance = tolerance;
            _row = new double[4 * (_s.DegreeU + 1)]; _slope = new double[4 * (_s.DegreeU + 1)]; _scratch = new double[4 * (Math.Max(_s.DegreeU, _s.DegreeV) + 1)];
            _u0 = _v0 = double.MaxValue; _u1 = _v1 = double.MinValue;
            foreach (var loop in face.Loops) foreach (var trim in loop)
                for (var i = 0; i < trim.Curve.Points.Length; i += 3)
                {
                    double w = trim.Curve.Points[i + 2], u = trim.Curve.Points[i] / w, v = trim.Curve.Points[i + 1] / w;
                    _u0 = Math.Min(_u0, u); _u1 = Math.Max(_u1, u); _v0 = Math.Min(_v0, v); _v1 = Math.Max(_v1, v);
                }
            _u0 = Math.Max(_u0, _s.KnotsU[_s.DegreeU - 1]); _u1 = Math.Min(_u1, _s.KnotsU[_s.CountU - 1]);
            _v0 = Math.Max(_v0, _s.KnotsV[_s.DegreeV - 1]); _v1 = Math.Min(_v1, _s.KnotsV[_s.CountV - 1]);
            double[] us = _us = Places(_s.KnotsU, _s.DegreeU, _u0, _u1), vs = _vs = Places(_s.KnotsV, _s.DegreeV, _v0, _v1);
            _seeds = new (double, double, V3)[us.Length * vs.Length]; var k = 0;
            foreach (var u in us) foreach (var v in vs) { At(u, v, out var p, out var du, out var dv); if (V3.Cross(du, dv).Length > 1e-9 * du.Length * dv.Length) _seeds[k++] = (u, v, p); } // not at a pole
            Array.Resize(ref _seeds, k);
            double u0 = (_u0 + _u1) / 2, v0 = (_v0 + _v1) / 2; _isRoundU = (P(_u1, v0) - P(_u0, v0)).Length < .01 * tolerance; _isRoundV = (P(u0, _v1) - P(u0, _v0)).Length < .01 * tolerance;
        }

        private static double[] Places(double[] knots, int degree, double from, double to, int times = 1)
        {
            var at = new List<double> { from };
            at.AddRange(knots.Skip(degree - 1).Take(knots.Length - 2 * degree + 2).Where(t => t > from && t < to).Distinct()); at.Add(to);
            var parts = Math.Max(1, times * (degree == 1 ? 2 : 6) / (1 + at.Count / 30));
            var all = new List<double>();
            for (var i = 1; i < at.Count; i++) for (var k = 0; k < parts; k++) all.Add(at[i - 1] + (at[i] - at[i - 1]) * k / parts);
            all.Add(to); return [.. all];
        }

        /// <summary>De Boor's scheme on homogeneous points, with the first derivative.</summary>
        private void Curve(double[] knots, int p, int span, double t, ReadOnlySpan<double> points, Span<double> value, Span<double> slope)
        {
            var d = _scratch.AsSpan(0, 4 * (p + 1)); points[..d.Length].CopyTo(d);
            for (var r = 1; r <= p; r++)
            {
                if (r == p) { var h = knots[span + 1] - knots[span]; for (var c = 0; c < 4; c++) slope[c] = p * (d[4 * p + c] - d[4 * p - 4 + c]) / h; }
                for (var j = p; j >= r; j--)
                {
                    // Point j is between knots span - p + j and span + j - r + 1.
                    double lo = knots[span - p + j], hi = knots[span + j - r + 1], a = (t - lo) / (hi - lo);
                    for (var c = 0; c < 4; c++) d[4 * j + c] = (1 - a) * d[4 * j - 4 + c] + a * d[4 * j + c];
                }
            }
            d.Slice(4 * p, 4).CopyTo(value);
        }

        private static int Span(double[] knots, int degree, double t)
        {
            int i = degree - 1, last = knots.Length - degree - 1;
            while (i < last && !(knots[i + 1] > knots[i] && t < knots[i + 1])) i++;
            while (!(knots[i + 1] > knots[i])) i--;
            return i;
        }

        private double _lastU = double.NaN, _lastV = double.NaN; private int _spanU, _spanV; private bool _stay;
        private void At(double u, double v, out V3 point, out V3 du, out V3 dv)
        {
            int p = _s.DegreeU, q = _s.DegreeV;
            if (u != _lastU && !_stay) _spanU = Span(_s.KnotsU, p, _lastU = u);
            if (v != _lastV && !_stay) _spanV = Span(_s.KnotsV, q, _lastV = v);
            for (var i = 0; i <= p; i++) Curve(_s.KnotsV, q, _spanV, v, _s.Points.AsSpan(4 * ((_spanU - p + 1 + i) * _s.CountV + _spanV - q + 1)), _row.AsSpan(4 * i), _slope.AsSpan(4 * i));
            Curve(_s.KnotsU, p, _spanU, u, _row, _four, _four1);
            double w = _four[3]; point = new(_four[0] / w, _four[1] / w, _four[2] / w);
            du = new((_four1[0] - point.X * _four1[3]) / w, (_four1[1] - point.Y * _four1[3]) / w, (_four1[2] - point.Z * _four1[3]) / w);
            Curve(_s.KnotsU, p, _spanU, u, _slope, _four, _four1);
            dv = new((_four[0] - point.X * _four[3]) / w, (_four[1] - point.Y * _four[3]) / w, (_four[2] - point.Z * _four[3]) / w);
        }

        /// <summary>The distance to the smooth piece of the surface that a place is on. A step across a knot may lead anywhere.</summary>
        private double NearPiece(V3 p, double u, double v, out (double, double) at)
        {
            _spanU = Span(_s.KnotsU, _s.DegreeU, u); _spanV = Span(_s.KnotsV, _s.DegreeV, v); _stay = true;
            var off = Near(p, u, v, out at);
            _stay = false; _lastU = _lastV = double.NaN;
            return off;
        }

        /// <summary>The distance to the surface, walking from one place on it.</summary>
        internal double Near(V3 p, double u, double v, out (double, double) at)
        {
            double a0 = _s.KnotsU[_s.DegreeU - 1], a1 = _s.KnotsU[_s.CountU - 1], b0 = _s.KnotsV[_s.DegreeV - 1], b1 = _s.KnotsV[_s.CountV - 1], best = double.MaxValue;
            if (_stay) (a0, a1, b0, b1) = (_s.KnotsU[_spanU], _s.KnotsU[_spanU + 1], _s.KnotsV[_spanV], _s.KnotsV[_spanV + 1]);
            at = (u, v);
            for (var round = 0; round < 30; round++)
            {
                u = Math.Clamp(u, a0, a1); v = Math.Clamp(v, b0, b1);
                At(u, v, out var s, out var du, out var dv);
                var d = p - s; var length = d.Length;
                if (length < best) { var small = best - length < 1e-4 * _tolerance; best = length; at = (u, v); if (small) break; } else if (round > 3) break;
                double e = V3.Dot(du, du), f = V3.Dot(du, dv), g = V3.Dot(dv, dv), x = V3.Dot(d, du), y = V3.Dot(d, dv), det = e * g - f * f;
                bool edgeU = u == a0 && x < 0 || u == a1 && x > 0, edgeV = v == b0 && y < 0 || v == b1 && y > 0;
                if (edgeU || edgeV || det <= 1e-14 * e * g) { if (!edgeU && e > 0) u += x / e; if (!edgeV && g > 0) v += y / g; if (edgeU && edgeV) break; continue; }
                u += (x * g - y * f) / det; v += (y * e - x * f) / det;
            }
            return best;
        }

        /// <summary>As Near, but slow and sure, also beside a pole: goes to a better neighbour or halves the step.</summary>
        private double Walk(V3 p, double u, double v, out (double, double) at)
        {
            At(u, v, out var start, out _, out _); var off = (start - p).Length;
            for (double du = (_u1 - _u0) / _us.Length, dv = (_v1 - _v0) / _vs.Length, step = 1; step > 1e-7;)
            {
                double bu = u, bv = v, was = off;
                for (var i = -1; i <= 1; i++) for (var j = -1; j <= 1; j++)
                {
                    double a = Math.Clamp(u + i * step * du, _u0, _u1), b = Math.Clamp(v + j * step * dv, _v0, _v1); At(a, b, out var s, out _, out _);
                    if ((s - p).Length is var d && d < off) { off = d; bu = a; bv = b; }
                }
                if (off < was) { u = bu; v = bv; } else step /= 2;
            }
            at = (u, v); return off;
        }

        /// <summary>The distance to the surface from scratch.</summary>
        internal (double, double) Search(V3 p, out double distance)
        {
            distance = double.MaxValue; (double, double) at = default;
            var starts = _seeds.OrderBy(q => V3.Dot(q.P - p, q.P - p)).Take(64).ToArray(); // both sides of a seam are in the same place, and a whole ring may be nearer than the right one
            for (var i = 0; i < starts.Length + Math.Min(12, starts.Length) && distance > (i < starts.Length ? .01 : 1) * _tolerance; i++)
            {
                var seed = starts[i % starts.Length];
                var found = i < starts.Length ? NearPiece(p, seed.U, seed.V, out var place) : Walk(p, seed.U, seed.V, out place);
                if (found < distance) { distance = found; at = place; }
            }
            return at;
        }

        /// <summary>Places along a trim, on the surface.</summary>
        internal IEnumerable<V3> Along(CurveData c)
        {
            var points = new double[4 * c.Count];
            for (var i = 0; i < c.Count; i++) { points[4 * i] = c.Points[3 * i]; points[4 * i + 1] = c.Points[3 * i + 1]; points[4 * i + 3] = c.Points[3 * i + 2]; }
            for (var s = c.Degree - 1; s < c.Count - 1; s++)
            {
                if (!(c.Knots[s + 1] > c.Knots[s])) continue;
                for (var k = 0; k <= 8; k++)
                {
                    Plain(c.Knots, c.Degree, s, c.Knots[s] + (c.Knots[s + 1] - c.Knots[s]) * k / 8, points.AsSpan(4 * (s - c.Degree + 1)));
                    At(Math.Clamp(_four[0] / _four[3], _u0, _u1), Math.Clamp(_four[1] / _four[3], _v0, _v1), out var p, out _, out _);
                    yield return p;
                }
            }
        }

        /// <summary>The area inside the trims, by rows across the parameters. Around is the length of the boundary.</summary>
        internal double Area(out double around)
        {
            around = Sides.Sum(s => (s.P1 - s.P).Length);
            double area = 0; var cuts = new List<double>();
            // The length of a steep curve needs several places in every span.
            var knots = _s.KnotsU.Distinct().Zip(_s.KnotsU.Distinct().Skip(1), (a, b) => Enumerable.Range(0, 8).Select(i => a + (b - a) * i / 8)).SelectMany(k => k).Where(k => k > _u0 && k < _u1).ToArray();
            // In every span, however short it is.
            var spans = _s.KnotsV.Where(k => k > _v0 && k < _v1).Prepend(_v0).Append(_v1).Distinct().ToArray(); var rows = Math.Max(8, 200 / (spans.Length - 1));
            for (var r = 0; r < rows * (spans.Length - 1); r++)
            {
                double low = spans[r / rows], high = (spans[r / rows + 1] - low) / rows, v = low + (r % rows + .5) * high; cuts.Clear();
                foreach (var (u, a, u1, b, _, _) in Sides) if (a <= v != b <= v) cuts.Add(u + (u1 - u) * (v - a) / (b - a));
                cuts.Sort();
                for (var i = 0; i + 1 < cuts.Count; i += 2)
                {
                    double from = Math.Clamp(cuts[i], _u0, _u1), to = Math.Clamp(cuts[i + 1], _u0, _u1);
                    foreach (var k in knots.Where(k => k > from && k < to).Append(to).ToArray())
                    {
                        foreach (var (x, w) in new[] { (.1127016654, .2777777778), (.5, .4444444444), (.8872983346, .2777777778) })
                        { At(from + (k - from) * x, v, out _, out var du, out var dv); area += V3.Cross(du, dv).Length * w * (k - from) * high; }
                        from = k;
                    }
                }
            }
            return area;
        }

        private List<(double U, double V, double U1, double V1, V3 P, V3 P1)> Sides
        {
            get
            {
                if (_sides is not null) return _sides;
                _sides = [];
                double[] us = Places(_s.KnotsU, _s.DegreeU, _u0, _u1, 8), vs = Places(_s.KnotsV, _s.DegreeV, _v0, _v1, 8);
                foreach (var loop in _face.Loops)
                {
                    var chain = new List<(double U, double V, V3 P)>();
                    foreach (var trim in loop)
                    {
                        var c = trim.Curve; int p = c.Degree; var points = new double[4 * c.Count];
                        for (var i = 0; i < c.Count; i++) { points[4 * i] = c.Points[3 * i]; points[4 * i + 1] = c.Points[3 * i + 1]; points[4 * i + 3] = c.Points[3 * i + 2]; }
                        for (var s = p - 1; s < c.Count - 1; s++)
                        {
                            if (!(c.Knots[s + 1] > c.Knots[s])) continue;
                            const int parts = 64; var (u, v) = On(0);
                            for (var k = 0; k < parts; k++)
                            {
                                // Also between all knots of the surface that it crosses, because many of those may be in a short part.
                                var (u1, v1) = On((k + 1d) / parts);
                                foreach (var x in Between(us, u, u1).Concat(Between(vs, v, v1)).Order().Prepend(0).ToArray())
                                {
                                    var (a, b) = x == 0 ? (u, v) : On((k + x) / parts);
                                    At(Math.Clamp(a, _u0, _u1), Math.Clamp(b, _v0, _v1), out var place, out _, out _); chain.Add((a, b, place));
                                }
                                (u, v) = (u1, v1);
                            }

                            (double, double) On(double x)
                            {
                                Plain(c.Knots, p, s, c.Knots[s] + (c.Knots[s + 1] - c.Knots[s]) * x, points.AsSpan(4 * (s - p + 1)));
                                return (_four[0] / _four[3], _four[1] / _four[3]);
                            }
                        }
                    }
                    for (var i = 0; i < chain.Count; i++) { var (a, b) = (chain[i], chain[(i + 1) % chain.Count]); _sides.Add((a.U, a.V, b.U, b.V, a.P, b.P)); }
                }
                return _sides;
            }
        }

        /// <summary>The places strictly between two others, as parts of the way.</summary>
        private static IEnumerable<double> Between(double[] places, double from, double to)
        {
            var i = Array.BinarySearch(places, Math.Min(from, to));
            for (i = i < 0 ? ~i : i + 1; i < places.Length && places[i] < Math.Max(from, to); i++) yield return (places[i] - from) / (to - from);
        }

        private bool IsInside(double u, double v) => IsInside(u, Row(v));
        private static bool IsInside(double u, double[] row) => row.Count(at => u < at) % 2 == 1;

        /// <summary>Where a row across the parameters crosses the trims.</summary>
        private double[] Row(double v) => [.. Sides.Where(s => s.V > v != s.V1 > v).Select(s => s.U + (s.U1 - s.U) * (v - s.V) / (s.V1 - s.V))];

        /// <summary>The furthest that a curve is from the surface, and with a view in the drawing from the true outline.</summary>
        internal (double Off, double Beside) Follows(CurveData curve, V3? view = null)
        {
            double off = 0, beside = 0; (double U, double V)? last = null;
            foreach (var p in Check.Places(curve, 7))
            {
                var d = double.MaxValue; (double U, double V) at = default;
                if (last is { } l) d = Near(p, l.U, l.V, out at);
                if (d > _tolerance) at = Search(p, out d);
                off = Math.Max(off, d); last = at;
                if (view is { } d1) beside = Math.Max(beside, Beside(at.U, at.V, d1));
            }
            return (off, beside);
        }

        /// <summary>Places on the true outline inside the face: between any two neighbours of a fine grid that show different sides.</summary>
        internal IEnumerable<V3> Outline(V3 view) => Changes((_, n) => V3.Dot(n, view), 1e-5);

        /// <summary>Places inside the face on the true cut with a plane.</summary>
        internal IEnumerable<V3> Cut(V3 origin, V3 normal) => Changes((p, _) => V3.Dot(p - origin, normal), .01 * _tolerance);

        private V3 P(double u, double v) { At(u, v, out var p, out _, out _); return p; }

        /// <summary>The cosine between the normal and a view. There is none at a pole.</summary>
        private double Cosine(double u, double v, V3 view) { At(Math.Clamp(u, _u0, _u1), Math.Clamp(v, _v0, _v1), out _, out var du, out var dv); var n = V3.Cross(du, dv); return V3.Dot(n, view) / n.Length; }

        /// <summary>How far a place is from the outline in the drawing. The outline goes through a circle around it when the surface shows both
        /// its sides there. Along the view that may be a wide circle and still no distance in the drawing. Where the surface is seen edge-on
        /// within 0.0001, it is on the outline within 0.005 mm for any radius up to a kilometre.</summary>
        private double Beside(double u, double v, V3 view)
        {
            At(u, v, out var p, out var du, out var dv); double e = V3.Dot(du, du), f = V3.Dot(du, dv), g = V3.Dot(dv, dv), square = e * g - f * f, half = (_u1 - _u0) / 2;
            double x = V3.Dot(view, du), y = V3.Dot(view, dv), least = double.PositiveInfinity, here = Cosine(u, v, view); if (Math.Abs(here) <= 1e-4) return 0;
            // The first one is along the view, and mostly it is enough. A pole shows no side of its own, so there it must be both sides.
            for (var i = 0; i < 16 && least > .1 * _tolerance; i++)
            {
                double inside = 0;
                for (var circle = .001 * _tolerance; circle < 100 * least && circle < 1e4 * _tolerance; circle *= 1.25)
                {
                    if (double.IsNaN(here) ? Enumerable.Range(0, 16).Select(k => Look(k, circle).Side).Distinct().Count() == 1 : Look(i, circle).Side == Math.Sign(here)) { inside = circle; continue; }
                    for (var round = 0; round < 12 && !double.IsNaN(here); round++) { var middle = (inside + circle) / 2; if (Look(i, middle).Side == Math.Sign(here)) inside = middle; else circle = middle; }
                    least = Math.Min(least, Look(i, circle).Far); break;
                }
            }
            return least;

            (int Side, double Far) Look(int i, double circle)
            {
                var (sin, cos) = Math.SinCos(Math.PI * i / 8); double turn = sin / Math.Sqrt(square), a = circle * (cos * (x * g - y * f) / square - turn * y), b = circle * (cos * (y * e - x * f) / square + turn * x);
                // At a pole, or this close to it, the circle goes all the way around.
                if (!(circle < half * Math.Sqrt(e))) (a, b) = (cos * half, sin * circle / Math.Max(du.Length, dv.Length));
                double u1 = Within(u + a, _u0, _u1, _isRoundU), v1 = Within(v + b, _v0, _v1, _isRoundV), side = Cosine(u1, v1, view); var d = P(u1, v1) - p;
                return (double.IsNaN(side) || Math.Abs(side) <= 2e-6 ? 0 : Math.Sign(side), (d - view * V3.Dot(d, view)).Length);
            }
            static double Within(double x, double low, double high, bool isRound) => isRound && x < low ? Math.Max(low, x + high - low) : isRound && x > high ? Math.Min(high, x + low - high) : Math.Clamp(x, low, high);
        }

        private (double U, double V, V3 P, V3 N, bool IsInside)[,]? _grid;

        /// <summary>Where a value of place and normal goes from above zero to below it. So near to zero its sign says nothing.</summary>
        private IEnumerable<V3> Changes(Func<V3, V3, double> value, double nothing)
        {
            if (_grid is null)
            {
                // Not at the same places as the triangles.
                double[] us = [.. Places(_s.KnotsU, _s.DegreeU, _u0, _u1, 6).Skip(1).SkipLast(1).Select(u => u + 1e-4 * (_u1 - _u0))], vs = [.. Places(_s.KnotsV, _s.DegreeV, _v0, _v1, 6).Skip(1).SkipLast(1).Select(v => v + 1e-4 * (_v1 - _v0))];
                _grid = new (double, double, V3, V3, bool)[us.Length, vs.Length];
                for (var j = 0; j < vs.Length; j++) { var row = Row(vs[j]); for (var i = 0; i < us.Length; i++) { var (p, n) = Of(us[i], vs[j]); _grid[i, j] = (us[i], vs[j], p, n, IsInside(us[i], row)); } }
            }
            int Side(int i, int j) => i < _grid.GetLength(0) && j < _grid.GetLength(1) && _grid[i, j] is { IsInside: true } at && value(at.P, at.N) is var x && Math.Abs(x) > nothing ? Math.Sign(x) : 0;
            for (var i = 0; i < _grid.GetLength(0); i++) for (var j = 0; j < _grid.GetLength(1); j++)
            {
                var side = Side(i, j); if (side == 0) continue;
                foreach (var (i1, j1) in new[] { (i + 1, j), (i, j + 1) })
                {
                    if (Side(i1, j1) != -side) continue;
                    double lo = 0, hi = 1, du = _grid[i1, j1].U - _grid[i, j].U, dv = _grid[i1, j1].V - _grid[i, j].V, u = _grid[i, j].U, v = _grid[i, j].V;
                    for (var round = 0; round < 20; round++) { var mid = (lo + hi) / 2; var (p, n) = Of(u + du * mid, v + dv * mid); if (value(p, n) > 0 == side > 0) lo = mid; else hi = mid; }
                    if (IsInside(u + du * lo, v + dv * lo)) yield return P(u + du * lo, v + dv * lo);
                }
            }

            (V3, V3) Of(double u, double v) { At(u, v, out var p, out var du, out var dv); var n = V3.Cross(du, dv); return (p, n * (1 / n.Length)); }
        }

        internal double ToBoundary(V3 p) => Sides.Min(s => ToLine(p, s.P, s.P1));

        /// <summary>Places within the trims: in every span however short, and close to the boundary, where a strip could be missing.</summary>
        internal IEnumerable<V3> Inside(Random random, int count)
        {
            static double Any(double[] places, double x) { var i = Math.Min((int)(x * (places.Length - 1)), places.Length - 2); return places[i] + (x * (places.Length - 1) - i) * (places[i + 1] - places[i]); }
            for (var tries = 0; tries < 8 * count && count > 0; tries++)
            {
                double u, v;
                if (tries % 2 == 0) { u = Any(_us, random.NextDouble()); v = Any(_vs, random.NextDouble()); }
                else
                {
                    var side = Sides[random.Next(Sides.Count)]; double at = random.NextDouble(), near = Math.Pow(10, -1 - 3 * random.NextDouble());
                    u = side.U + (side.U1 - side.U) * at + (_u1 - _u0) * near * (2 * random.NextDouble() - 1); v = side.V + (side.V1 - side.V) * at + (_v1 - _v0) * near * (2 * random.NextDouble() - 1);
                }
                if (u < _u0 || u > _u1 || v < _v0 || v > _v1 || !IsInside(u, v)) continue;
                count--; At(u, v, out var p, out _, out _);
                yield return p;
            }
        }

        /// <summary>How far a place on a triangle is outside the true face: nothing when the surface within the trims is as close as it should be.</summary>
        internal double Outside(V3 p)
        {
            bool Good(double off, double u, double v) => off <= 1.02 * _tolerance && IsInside(u, v);
            // Several starts, because a surface may come back near itself.
            var starts = _seeds.OrderBy(q => V3.Dot(q.P - p, q.P - p)).Take(64).ToArray();
            foreach (var q in starts) { var off = NearPiece(p, q.U, q.V, out var at); if (Good(off, at.Item1, at.Item2)) return 0; }
            foreach (var q in starts.Take(8)) { var off = Walk(p, q.U, q.V, out var at); if (Good(off, at.Item1, at.Item2)) return 0; }
            return ToBoundary(p);
        }

        private void Plain(double[] knots, int p, int span, double t, ReadOnlySpan<double> points)
        {
            var d = points[..(4 * (p + 1))].ToArray();
            for (var r = 1; r <= p; r++)
                for (var j = p; j >= r; j--)
                {
                    double lo = knots[span - p + j], hi = knots[span + j - r + 1], a = (t - lo) / (hi - lo);
                    for (var c = 0; c < 4; c++) d[4 * j + c] = (1 - a) * d[4 * j - 4 + c] + a * d[4 * j + c];
                }
            d.AsSpan(4 * p, 4).CopyTo(_four);
        }
    }
}
