namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>What one face needs: nothing, a flat outline, or a grid of steps in the parameters of its surface.</summary>
internal sealed class FaceGrid
{
    /// <summary>The boundary is a point or a line in the parameters.</summary>
    internal bool Nothing;

    /// <summary>Two square unit directions of a flat face.</summary>
    internal bool Flat;
    internal Vec Origin, Right, Up;

    /// <summary>Grid lines, and which of them are sharp folds.</summary>
    internal double[] U = [], V = [];
    internal bool[] FoldU = [], FoldV = [];

    /// <summary>From parameters to steps: grid line i is at i.</summary>
    internal static double ToSteps(double[] lines, double t)
    {
        // A trim that leaves its surface goes along the side of the surface instead.
        t = Math.Clamp(t, lines[0], lines[^1]);
        int lo = 0, hi = lines.Length - 1;
        while (hi - lo > 1) { var mid = (lo + hi) >> 1; if (lines[mid] <= t) lo = mid; else hi = mid; }
        return lo + (t - lines[lo]) / (lines[lo + 1] - lines[lo]);
    }

    internal static double FromSteps(double[] lines, double x)
    {
        var i = Math.Clamp((int)x, 0, lines.Length - 2);
        return lines[i] + (x - i) * (lines[i + 1] - lines[i]);
    }
}

/// <summary>Chooses the grid of one face after another. For one thread.</summary>
internal sealed class FaceGridMaker(double tolerance, Effort effort)
{
    /// <summary>A full turn gets at least eight steps, however small it is.</summary>
    internal const double Turn = Math.PI / 4;

    /// <summary>At a fold the surface or curve must be cut. It is one when the direction changes a lot (in radians), or when a chord over
    /// the shorter of the two spans beside it would already use a good part of the tolerance. Smaller ones count as bending.</summary>
    internal static bool IsFold(double angle, double jump, double shorter, double tolerance) => angle > .15 || jump * shorter > .8 * tolerance;

    /// <summary>More samples or grid points than this in one face are left to another mesher.</summary>
    private const int Most = 500_000;

    private static readonly double[] Shares = [.03, .15, .3, .5, .7, .85, .97];

    private readonly SurfaceEvaluator _surface = new(effort);
    private readonly Steps _steps = new(effort);
    private readonly List<double> _cuts = [];
    private readonly Direction _inU = new(), _inV = new();
    private (Vec Du, Vec Dv, Vec Duv, Vec Normal)[] _samples = [];

    /// <summary>Bending along one parameter direction, the largest found across the other.</summary>
    private sealed class Direction
    {
        internal readonly List<double> At = [];
        internal readonly List<int> Span = [];
        internal double[] Bend = [], Twist = [], Turned = [], Jump = [];

        /// <summary>Places that must be where sample I is: both sides of each knot, and all of a span that is too short to be used.</summary>
        internal readonly List<(double At, int Span, int I)> Same = [];

        /// <summary>Several places in each knot span, both ends included, so each knot is seen from both sides.</summary>
        internal void Sample(double[] knots, int degree, int count, double from, double to)
        {
            At.Clear(); Span.Clear(); Same.Clear();
            int first = Spline.Span(knots, degree, count, from, -1), last = Spline.Span(knots, degree, count, to, -1);
            for (var s = first; s <= last; s++)
            {
                double a = Math.Max(from, knots[s]), b = Math.Min(to, knots[s + 1]);
                if (!(b > a)) continue;
                var isShort = b - a <= Spline.Least * (to - from);
                if (At.Count > 0 && !isShort) Same.Add((a, s, At.Count - 1));
                for (var k = 0; k <= degree; k++)
                {
                    var at = k == degree ? b : a + (b - a) * k / degree;
                    if (isShort) Same.Add((at, s, Math.Max(At.Count - 1, 0))); else { At.Add(at); Span.Add(s); }
                }
            }
            if (Bend.Length < At.Count) { var n = 2 * At.Count; Bend = new double[n]; Twist = new double[n]; Turned = new double[n]; Jump = new double[n]; }
            else { Array.Clear(Bend); Array.Clear(Twist); Array.Clear(Turned); Array.Clear(Jump); }
        }

        /// <summary>Whether the first sample of a span is on a fold.</summary>
        internal bool IsFold(int i, double tolerance)
        {
            int a = i - 1, b = i;
            while (a > 0 && Span[a - 1] == Span[i - 1]) a--;
            while (b < At.Count - 1 && Span[b + 1] == Span[i]) b++;
            return FaceGridMaker.IsFold(Turned[i], Jump[i], Math.Min(At[i - 1] - At[a], At[b] - At[i]), tolerance);
        }

        internal void Fill(Steps steps, double twist, double tolerance)
        {
            steps.Begin(At[0]);
            double bend = 0, turned = 0;
            for (var i = 1; i < At.Count; i++)
            {
                if (Span[i] != Span[i - 1])
                {
                    if (IsFold(i, tolerance)) steps.Break(At[i]);
                    else { bend = Jump[i]; turned = Turned[i]; }
                    continue;
                }
                var width = At[i] - At[i - 1];
                steps.Cell(At[i], Math.Max(Bend[i - 1], Bend[i]) + twist * Math.Max(Twist[i - 1], Twist[i]) + bend / width, (Turned[i] + turned) / Turn);
                bend = turned = 0;
            }
        }
    }

    internal FaceGrid Make(FaceData face)
    {
        var s = face.Surface;
        double u0 = double.MaxValue, u1 = double.MinValue, v0 = u0, v1 = u1;
        foreach (var loop in face.Loops)
            foreach (var trim in loop)
                for (var i = 0; i < trim.Curve.Points.Length; i += 3)
                {
                    double w = trim.Curve.Points[i + 2], u = trim.Curve.Points[i] / w, v = trim.Curve.Points[i + 1] / w;
                    u0 = Math.Min(u0, u); u1 = Math.Max(u1, u); v0 = Math.Min(v0, v); v1 = Math.Max(v1, v);
                }
        if (!(u1 > u0) || !(v1 > v0)) return new() { Nothing = true };
        if (Plane(s) is { } flat) return flat;
        _surface.Bind(s);
        u0 = Math.Max(u0, _surface.U0); u1 = Math.Min(u1, _surface.U1); v0 = Math.Max(v0, _surface.V0); v1 = Math.Min(v1, _surface.V1);
        // Fewer digits than this would be left for places inside.
        if (!(u1 - u0 > 1e-9 * Math.Max(Math.Abs(_surface.U0), Math.Abs(_surface.U1))) || !(v1 - v0 > 1e-9 * Math.Max(Math.Abs(_surface.V0), Math.Abs(_surface.V1))))
            throw new BadGeometry("a face uses too little of its surface");

        _inU.Sample(s.KnotsU, s.DegreeU, s.CountU, u0, u1);
        _inV.Sample(s.KnotsV, s.DegreeV, s.CountV, v0, v1);
        if ((long)(_inU.At.Count + _inU.Same.Count) * (_inV.At.Count + _inV.Same.Count) > Most) throw new BadGeometry("a surface has too many parts");
        foreach (var (at, span, i) in _inU.Same) for (var j = 0; j < _inV.At.Count; j++) Same(at, span, _inV.At[j], _inV.Span[j], _inU.At[i], _inU.Span[i], _inV.At[j], _inV.Span[j]);
        foreach (var (at, span, j) in _inV.Same) for (var i = 0; i < _inU.At.Count; i++) Same(_inU.At[i], _inU.Span[i], at, span, _inU.At[i], _inU.Span[i], _inV.At[j], _inV.Span[j]);
        Measure(out var ratio);
        // Both directions share the tolerance, in the proportion that needs the fewest pieces.
        double best = double.MaxValue, share = .5;
        foreach (var part in Shares)
        {
            _inU.Fill(_steps, ratio, tolerance); double n = _steps.Count(part * Target);
            _inV.Fill(_steps, 1 / ratio, tolerance); n *= _steps.Count((1 - part) * Target);
            if (n < best) { best = n; share = part; }
        }
        if (best > Most) throw new BadGeometry("a face needs too many points");
        var grid = new FaceGrid();
        (grid.U, grid.FoldU) = Lines(_inU, ratio, share * Target);
        (grid.V, grid.FoldV) = Lines(_inV, 1 / ratio, (1 - share) * Target);
        return grid;
    }

    /// <summary>Leaves something for triangles that do not fit the grid.</summary>
    private double Target => .88 * tolerance;

    private (double[], bool[]) Lines(Direction d, double twist, double allowed)
    {
        d.Fill(_steps, twist, tolerance); _steps.Place(allowed, _cuts);
        var folds = new bool[_cuts.Count];
        for (int i = 1, k = 0; i < d.At.Count; i++)
            if (d.Span[i] != d.Span[i - 1] && d.IsFold(i, tolerance)) { while (_cuts[k] < d.At[i]) k++; folds[k] = true; }
        return ([.. _cuts], folds);
    }

    /// <summary>Within a knot nothing is looked at, so nothing may happen there.</summary>
    internal const double Still = .05;

    private void Same(double u, int spanU, double v, int spanV, double u1, int spanU1, double v1, int spanV1)
    {
        _surface.At(u, v, 0, spanU, spanV); var p = _surface.P;
        _surface.At(u1, v1, 0, spanU1, spanV1);
        if (!((_surface.P - p).Length <= Still * tolerance)) throw new BadGeometry("a surface is torn or folded within a knot");
    }

    /// <summary>Looks at the surface in every sample of both directions.</summary>
    private void Measure(out double ratio)
    {
        int nu = _inU.At.Count, nv = _inV.At.Count;
        if (_samples.Length < nu * nv) _samples = new (Vec, Vec, Vec, Vec)[2 * nu * nv];
        double sumU = 0, sumV = 0, mostU = 0, mostV = 0;
        for (var i = 0; i < nu; i++)
            for (var j = 0; j < nv; j++)
            {
                _surface.At(_inU.At[i], _inV.At[j], 2, _inU.Span[i], _inV.Span[j]);
                _inU.Bend[i] = Math.Max(_inU.Bend[i], _surface.Duu.Length);
                _inV.Bend[j] = Math.Max(_inV.Bend[j], _surface.Dvv.Length);
                _samples[i * nv + j] = (_surface.Du, _surface.Dv, _surface.Duv, default);
                double lu = _surface.Du.Length, lv = _surface.Dv.Length;
                sumU += lu; sumV += lv; mostU = Math.Max(mostU, lu); mostV = Math.Max(mostV, lv);
            }
        ratio = sumU > 0 && sumV > 0 ? sumU / sumV : 1;
        // At a pole one tangent is nothing but rounding, and has no direction.
        double leastU = 1e-6 * mostU, leastV = 1e-6 * mostV;
        for (var i = 0; i < nu; i++)
            for (var j = 0; j < nv; j++)
            {
                var (du, dv, twist, _) = _samples[i * nv + j];
                double lu = du.Length, lv = dv.Length;
                if (i > 0) Compare(_inU, i, _samples[(i - 1) * nv + j].Du, du, leastU);
                if (j > 0) Compare(_inV, j, _samples[i * nv + j - 1].Dv, dv, leastV);
                var n = Vec.Cross(du, dv); var area = n.Length;
                if (lu <= leastU || lv <= leastV || area <= 1e-6 * lu * lv) continue;
                _samples[i * nv + j].Normal = n;
                // No triangle would reach into a part that lies back over the rest. At a knot it is a fold, where triangles are cut.
                if (i > 0 && _inU.Span[i] == _inU.Span[i - 1] && Vec.Dot(n, _samples[(i - 1) * nv + j].Normal) < 0 || j > 0 && _inV.Span[j] == _inV.Span[j - 1] && Vec.Dot(n, _samples[i * nv + j - 1].Normal) < 0)
                    throw new BadGeometry("a surface turns back between two knots");
                // Twist within the surface does no harm, unlike twist out of it.
                var off = Math.Abs(Vec.Dot(twist, n)) / area;
                _inU.Twist[i] = Math.Max(_inU.Twist[i], off); _inV.Twist[j] = Math.Max(_inV.Twist[j], off);
            }
    }

    private static void Compare(Direction d, int i, Vec a, Vec b, double least)
    {
        if (d.Span[i] != d.Span[i - 1]) d.Jump[i] = Math.Max(d.Jump[i], (b - a).Length);
        if (a.Length > least && b.Length > least) d.Turned[i] = Math.Max(d.Turned[i], Angle(a, b));
    }

    internal static double Angle(Vec a, Vec b)
    {
        double x = Vec.Dot(a, b), y = Vec.Cross(a, b).Length;
        return y == 0 && x >= 0 ? 0 : Math.Atan2(y, x);
    }

    /// <summary>The plane of a surface that is one flat piece with four corners. Other flat surfaces may fold back over themselves, so they go
    /// the way of the curved ones.</summary>
    private FaceGrid? Plane(SurfaceData s)
    {
        if (s is not { DegreeU: 1, DegreeV: 1, CountU: 2, CountV: 2 }) return null;
        Vec At(int i) => new Vec(s.Points[4 * i], s.Points[4 * i + 1], s.Points[4 * i + 2]) * (1 / s.Points[4 * i + 3]);
        Vec a = At(0), b = At(2), c = At(3), d = At(1), normal = Vec.Cross(c - a, d - b); var size = normal.Length;
        if (!(size > 0)) return null;
        normal *= 1 / size;
        // All corners turn the same way, by an angle that is not just rounding.
        bool Turns(Vec p, Vec q, Vec r) => Vec.Dot(Vec.Cross(q - p, r - q), normal) > 1e-6 * size;
        if (!Turns(a, b, c) || !Turns(b, c, d) || !Turns(c, d, a) || !Turns(d, a, b)) return null;
        if (Math.Abs(Vec.Dot(b - a, normal)) + Math.Abs(Vec.Dot(c - a, normal)) + Math.Abs(Vec.Dot(d - a, normal)) > .01 * tolerance) return null;
        var right = b - a; right *= 1 / right.Length;
        return new() { Flat = true, Origin = a, Right = right, Up = Vec.Cross(normal, right) };
    }
}
