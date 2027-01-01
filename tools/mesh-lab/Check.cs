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

    private sealed class Surface
    {
        private readonly SurfaceData _s; private readonly FaceData _face;
        private readonly double _u0, _u1, _v0, _v1, _tolerance; // the part inside the trims
        private readonly (double U, double V, V3 P)[] _seeds;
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
            double[] us = Places(_s.KnotsU, _s.DegreeU, _u0, _u1), vs = Places(_s.KnotsV, _s.DegreeV, _v0, _v1);
            _seeds = new (double, double, V3)[us.Length * vs.Length]; var k = 0;
            foreach (var u in us) foreach (var v in vs) { At(u, v, out var p, out var du, out var dv); if (V3.Cross(du, dv).Length > 1e-9 * du.Length * dv.Length) _seeds[k++] = (u, v, p); } // not at a pole
            Array.Resize(ref _seeds, k);
        }

        private static double[] Places(double[] knots, int degree, double from, double to)
        {
            var at = new List<double> { from };
            at.AddRange(knots.Skip(degree - 1).Take(knots.Length - 2 * degree + 2).Where(t => t > from && t < to).Distinct()); at.Add(to);
            var parts = Math.Max(1, (degree == 1 ? 2 : 6) / (1 + at.Count / 30));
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

        private double _lastU = double.NaN, _lastV = double.NaN; private int _spanU, _spanV;
        private void At(double u, double v, out V3 point, out V3 du, out V3 dv)
        {
            int p = _s.DegreeU, q = _s.DegreeV;
            if (u != _lastU) _spanU = Span(_s.KnotsU, p, _lastU = u);
            if (v != _lastV) _spanV = Span(_s.KnotsV, q, _lastV = v);
            for (var i = 0; i <= p; i++) Curve(_s.KnotsV, q, _spanV, v, _s.Points.AsSpan(4 * ((_spanU - p + 1 + i) * _s.CountV + _spanV - q + 1)), _row.AsSpan(4 * i), _slope.AsSpan(4 * i));
            Curve(_s.KnotsU, p, _spanU, u, _row, _four, _four1);
            double w = _four[3]; point = new(_four[0] / w, _four[1] / w, _four[2] / w);
            du = new((_four1[0] - point.X * _four1[3]) / w, (_four1[1] - point.Y * _four1[3]) / w, (_four1[2] - point.Z * _four1[3]) / w);
            Curve(_s.KnotsU, p, _spanU, u, _slope, _four, _four1);
            dv = new((_four[0] - point.X * _four[3]) / w, (_four[1] - point.Y * _four[3]) / w, (_four[2] - point.Z * _four[3]) / w);
        }

        /// <summary>The distance to the surface, walking from one place on it.</summary>
        internal double Near(V3 p, double u, double v, out (double, double) at)
        {
            double a0 = _s.KnotsU[_s.DegreeU - 1], a1 = _s.KnotsU[_s.CountU - 1], b0 = _s.KnotsV[_s.DegreeV - 1], b1 = _s.KnotsV[_s.CountV - 1], best = double.MaxValue;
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

        /// <summary>The distance to the surface from scratch.</summary>
        internal (double, double) Search(V3 p, out double distance)
        {
            distance = double.MaxValue; (double, double) at = default; var below = -1d;
            for (var round = 0; round < 12; round++)
            {
                var near = double.MaxValue; var k = -1;
                for (var i = 0; i < _seeds.Length; i++) { var o = _seeds[i].P - p; var d = V3.Dot(o, o); if (d < near && d > below) { near = d; k = i; } }
                if (k < 0) break;
                below = near;
                var found = Near(p, _seeds[k].U, _seeds[k].V, out var place);
                if (found < distance) { distance = found; at = place; }
                if (distance < .01 * _tolerance) break;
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
            around = 0; var sides = new List<(double U, double V, double U1, double V1)>();
            foreach (var loop in _face.Loops)
            {
                var chain = new List<(double U, double V)>();
                foreach (var trim in loop)
                {
                    var c = trim.Curve; int p = c.Degree; var points = new double[4 * c.Count];
                    for (var i = 0; i < c.Count; i++) { points[4 * i] = c.Points[3 * i]; points[4 * i + 1] = c.Points[3 * i + 1]; points[4 * i + 3] = c.Points[3 * i + 2]; }
                    for (var s = p - 1; s < c.Count - 1; s++)
                    {
                        if (!(c.Knots[s + 1] > c.Knots[s])) continue;
                        var parts = p == 1 ? 1 : 16;
                        for (var k = 0; k < parts; k++)
                        {
                            var t = c.Knots[s] + (c.Knots[s + 1] - c.Knots[s]) * k / parts;
                            if (k == 0 && p == 1) chain.Add((points[4 * (s - p + 1)] / points[4 * (s - p + 1) + 3], points[4 * (s - p + 1) + 1] / points[4 * (s - p + 1) + 3]));
                            else { Plain(c.Knots, p, s, t, points.AsSpan(4 * (s - p + 1))); chain.Add((_four[0] / _four[3], _four[1] / _four[3])); }
                        }
                    }
                }
                for (var i = 0; i < chain.Count; i++)
                {
                    var (a, b) = (chain[i], chain[(i + 1) % chain.Count]); sides.Add((a.U, a.V, b.U, b.V));
                    At(Math.Clamp(a.U, _u0, _u1), Math.Clamp(a.V, _v0, _v1), out var p0, out _, out _); At(Math.Clamp(b.U, _u0, _u1), Math.Clamp(b.V, _v0, _v1), out var p1, out _, out _);
                    around += (p1 - p0).Length;
                }
            }
            const int rows = 200; double area = 0, high = (_v1 - _v0) / rows; var cuts = new List<double>();
            var knots = _s.KnotsU.Where(k => k > _u0 && k < _u1).Distinct().ToArray();
            for (var r = 0; r < rows; r++)
            {
                var v = _v0 + (r + .5) * high; cuts.Clear();
                foreach (var (u, a, u1, b) in sides) if (a <= v != b <= v) cuts.Add(u + (u1 - u) * (v - a) / (b - a));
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
