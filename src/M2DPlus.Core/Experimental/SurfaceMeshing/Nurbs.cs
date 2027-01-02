namespace M2DPlus.Core.Experimental.SurfaceMeshing;

internal readonly record struct Vec(double X, double Y, double Z)
{
    public static Vec operator +(Vec a, Vec b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec operator -(Vec a, Vec b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec operator *(Vec a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public static double Dot(Vec a, Vec b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static Vec Cross(Vec a, Vec b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public double Length => Math.Sqrt(Dot(this, this));
}

/// <summary>Geometry that this mesher leaves to another one.</summary>
internal sealed class BadGeometry(string message) : Exception(message);

/// <summary>The parts of B-splines that curves and surfaces share. Knots are as in openNURBS: no extra one at either end.</summary>
internal static class Spline
{
    /// <summary>Higher ones could bend between the places that are looked at.</summary>
    internal const int MaxDegree = 3;

    /// <summary>A span shorter than this part of the whole only separates two knots that should be equal. No model has one.</summary>
    internal const double Least = 1e-9;

    /// <summary>Throws unless the numbers can describe a spline.</summary>
    internal static void Check(int degree, int count, double[] knots)
    {
        if (degree > MaxDegree) throw new BadGeometry("a curve or surface has a degree above 3");
        if (degree < 1 || count <= degree || knots.Length != count + degree - 1) throw new BadGeometry("a curve or surface has the wrong number of knots");
        for (var i = 1; i < knots.Length; i++) if (!(knots[i] >= knots[i - 1])) throw new BadGeometry("knots are out of order");
        for (var i = degree; i < knots.Length; i++) if (knots[i] == knots[i - degree]) throw new BadGeometry("a knot occurs too often");
        if (!(knots[count - 1] > knots[degree - 1]) || !double.IsFinite(knots[^1] - knots[0])) throw new BadGeometry("a curve or surface has no length in its parameters");
        for (var i = degree; i < count; i++)
            if (knots[i] > knots[i - 1] && knots[i] - knots[i - 1] < Least * (knots[count - 1] - knots[degree - 1])) throw new BadGeometry("knots are too close together");
    }

    /// <summary>The span i, from knot i to i + 1, that holds t. Looks at the last one first.</summary>
    internal static int Span(double[] knots, int degree, int count, double t, int last)
    {
        if (last >= degree - 1 && last <= count - 2 && knots[last] <= t && t < knots[last + 1]) return last;
        int lo = degree - 1, hi = count - 1;
        while (hi - lo > 1) { var mid = (lo + hi) >> 1; if (knots[mid] <= t) lo = mid; else hi = mid; }
        // At the very end, the last span with a length.
        while (lo > degree - 1 && !(knots[lo + 1] > knots[lo])) lo--;
        return lo;
    }

    /// <summary>The degree + 1 basis functions at t and their first and second derivatives, one row of degree + 1 after another.</summary>
    internal static void Basis(double[] k, int degree, int span, double t, int order, Span<double> n)
    {
        Span<double> low1 = stackalloc double[MaxDegree + 1], low2 = stackalloc double[MaxDegree + 1];
        n[0] = 1;
        for (var j = 1; j <= degree; j++)
        {
            if (order > 0 && j == degree) n[..j].CopyTo(low1);
            if (order > 1 && j == degree - 1) n[..j].CopyTo(low2);
            var saved = 0d;
            for (var r = 0; r < j; r++)
            {
                double hi = k[span + r + 1], lo = k[span + r + 1 - j], f = n[r] / (hi - lo);
                n[r] = saved + (hi - t) * f;
                saved = (t - lo) * f;
            }
            n[j] = saved;
        }
        if (order == 0) return;
        Differences(k, degree, span, low1, n.Slice(degree + 1, degree + 1));
        if (order == 1) return;
        var second = n.Slice(2 * degree + 2, degree + 1);
        if (degree == 1) { second.Clear(); return; }
        Span<double> slopes = stackalloc double[MaxDegree + 1];
        Differences(k, degree - 1, span, low2, slopes);
        Differences(k, degree, span, slopes, second);
    }

    /// <summary>Derivatives of degree p from values (or derivatives) of degree p - 1.</summary>
    private static void Differences(double[] k, int p, int span, ReadOnlySpan<double> low, Span<double> result)
    {
        var before = 0d;
        for (var r = 0; r < p; r++)
        {
            var next = p * low[r] / (k[span + r + 1] - k[span + r + 1 - p]);
            result[r] = before - next;
            before = next;
        }
        result[p] = before;
    }
}

/// <summary>Evaluates one curve after another. For one thread.</summary>
internal sealed class CurveEvaluator(Effort effort)
{
    private readonly double[] _n = new double[3 * (Spline.MaxDegree + 1)];
    private CurveData _c = null!;
    private int _span;

    /// <summary>The last result. Z stays 0 for a trim.</summary>
    internal Vec P, D, DD;
    internal double Start, End;

    internal void Bind(CurveData c)
    {
        _c = c; _span = -1;
        Start = c.Knots[c.Degree - 1]; End = c.Knots[c.Count - 1];
    }

    internal void At(double t, int order) => At(t, order, _span = Spline.Span(_c.Knots, _c.Degree, _c.Count, t, _span));

    /// <summary>As seen from one span, which matters at a knot.</summary>
    internal void At(double t, int order, int span)
    {
        effort.Spend(Effort.Curve);
        var c = _c; int p = c.Degree, size = c.Dimension + 1;
        Spline.Basis(c.Knots, p, span, t, order, _n);
        var points = c.Points.AsSpan((span - p + 1) * size, (p + 1) * size);
        var a = Sum(points, size, _n.AsSpan(0, p + 1), out var w);
        P = a * (1 / w);
        if (order == 0) return;
        var a1 = Sum(points, size, _n.AsSpan(p + 1, p + 1), out var w1);
        D = (a1 - P * w1) * (1 / w);
        if (order == 1) return;
        var a2 = Sum(points, size, _n.AsSpan(2 * p + 2, p + 1), out var w2);
        DD = (a2 - D * (2 * w1) - P * w2) * (1 / w);
    }

    /// <summary>The parameter between two others where the curve comes closest to a point.</summary>
    internal double Closest(Vec point, double lo, double hi)
    {
        var t = (lo + hi) / 2;
        for (var round = 0; round < 20; round++)
        {
            At(t, 1);
            var square = Vec.Dot(D, D);
            if (square == 0) break;
            var next = Math.Clamp(t + Vec.Dot(point - P, D) / square, lo, hi);
            if (Math.Abs(next - t) <= 1e-12 * (End - Start)) break;
            t = next;
        }
        return t;
    }

    private static Vec Sum(ReadOnlySpan<double> points, int size, ReadOnlySpan<double> n, out double w)
    {
        double x = 0, y = 0, z = 0; w = 0;
        for (int i = 0, o = 0; i < n.Length; i++, o += size)
        {
            var b = n[i];
            x += b * points[o]; y += b * points[o + 1];
            if (size == 4) z += b * points[o + 2];
            w += b * points[o + size - 1];
        }
        return new(x, y, z);
    }
}

/// <summary>Evaluates one surface after another. For one thread.</summary>
internal sealed class SurfaceEvaluator(Effort effort)
{
    private readonly double[] _nu = new double[3 * (Spline.MaxDegree + 1)], _nv = new double[3 * (Spline.MaxDegree + 1)];
    private SurfaceData _s = null!;
    private bool _rational;
    private int _spanU, _spanV, _orderU, _orderV, _atU, _atV;
    private double _u, _v;

    /// <summary>The last result.</summary>
    internal Vec P, Du, Dv, Duu, Duv, Dvv;
    internal double U0, U1, V0, V1;

    internal void Bind(SurfaceData s)
    {
        if (ReferenceEquals(s, _s)) return;
        _s = s; _spanU = _spanV = _atU = _atV = -1;
        U0 = s.KnotsU[s.DegreeU - 1]; U1 = s.KnotsU[s.CountU - 1];
        V0 = s.KnotsV[s.DegreeV - 1]; V1 = s.KnotsV[s.CountV - 1];
        _rational = false;
        for (var i = 3; i < s.Points.Length; i += 4) if (s.Points[i] != 1) { _rational = true; break; }
    }

    internal void At(double u, double v, int order)
    {
        _spanU = Spline.Span(_s.KnotsU, _s.DegreeU, _s.CountU, u, _spanU);
        _spanV = Spline.Span(_s.KnotsV, _s.DegreeV, _s.CountV, v, _spanV);
        At(u, v, order, _spanU, _spanV);
    }

    /// <summary>As seen from one span in each direction, which matters at a knot.</summary>
    internal void At(double u, double v, int order, int spanU, int spanV)
    {
        effort.Spend(Effort.Surface);
        var s = _s; int p = s.DegreeU, q = s.DegreeV;
        // Points on one grid line share its half of the work.
        if (u != _u || spanU != _atU || order > _orderU) { Spline.Basis(s.KnotsU, p, spanU, u, order, _nu); _u = u; _atU = spanU; _orderU = order; }
        if (v != _v || spanV != _atV || order > _orderV) { Spline.Basis(s.KnotsV, q, spanV, v, order, _nv); _v = v; _atV = spanV; _orderV = order; }
        ReadOnlySpan<double> nu = _nu, nv = _nv;
        double x = 0, y = 0, z = 0, w = 0, xu = 0, yu = 0, zu = 0, wu = 0, xv = 0, yv = 0, zv = 0, wv = 0;
        double xuu = 0, yuu = 0, zuu = 0, wuu = 0, xuv = 0, yuv = 0, zuv = 0, wuv = 0, xvv = 0, yvv = 0, zvv = 0, wvv = 0;
        for (var i = 0; i <= p; i++)
        {
            var row = s.Points.AsSpan(4 * ((spanU - p + 1 + i) * s.CountV + spanV - q + 1), 4 * (q + 1));
            double a = 0, b = 0, c = 0, d = 0, a1 = 0, b1 = 0, c1 = 0, d1 = 0, a2 = 0, b2 = 0, c2 = 0, d2 = 0;
            for (int j = 0, o = 0; j <= q; j++, o += 4)
            {
                double n = nv[j], px = row[o], py = row[o + 1], pz = row[o + 2], pw = row[o + 3];
                a += n * px; b += n * py; c += n * pz; d += n * pw;
                if (order == 0) continue;
                n = nv[q + 1 + j];
                a1 += n * px; b1 += n * py; c1 += n * pz; d1 += n * pw;
                if (order == 1) continue;
                n = nv[2 * q + 2 + j];
                a2 += n * px; b2 += n * py; c2 += n * pz; d2 += n * pw;
            }
            var m = nu[i];
            x += m * a; y += m * b; z += m * c; w += m * d;
            if (order == 0) continue;
            var m1 = nu[p + 1 + i];
            xu += m1 * a; yu += m1 * b; zu += m1 * c; wu += m1 * d;
            xv += m * a1; yv += m * b1; zv += m * c1; wv += m * d1;
            if (order == 1) continue;
            var m2 = nu[2 * p + 2 + i];
            xuu += m2 * a; yuu += m2 * b; zuu += m2 * c; wuu += m2 * d;
            xuv += m1 * a1; yuv += m1 * b1; zuv += m1 * c1; wuv += m1 * d1;
            xvv += m * a2; yvv += m * b2; zvv += m * c2; wvv += m * d2;
        }
        P = new(x, y, z); Du = new(xu, yu, zu); Dv = new(xv, yv, zv); Duu = new(xuu, yuu, zuu); Duv = new(xuv, yuv, zuv); Dvv = new(xvv, yvv, zvv);
        if (!_rational) return;
        var f = 1 / w;
        P *= f;
        if (order == 0) return;
        Du = (Du - P * wu) * f; Dv = (Dv - P * wv) * f;
        if (order == 1) return;
        Duu = (Duu - Du * (2 * wu) - P * wuu) * f;
        Duv = (Duv - Du * wv - Dv * wu - P * wuv) * f;
        Dvv = (Dvv - Dv * (2 * wv) - P * wvv) * f;
    }
}
