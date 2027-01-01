namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>Chooses the points along one edge after another, fine enough for the edge and the faces on both sides. For one thread.</summary>
internal sealed class EdgeSampler(double tolerance, Effort effort)
{
    /// <summary>How many steps of a face one side may be long.</summary>
    private const double Longest = 1.2;

    private readonly CurveEvaluator _curve = new(effort);
    private readonly TrimFollower _follower = new(tolerance, effort);
    private readonly Steps _steps = new(effort);
    private readonly List<double> _at = [], _breaks = [], _cuts = [], _halves = [];
    private readonly List<int> _span = [];
    private readonly (Vec Surface, Vec Normal)[] _beside = new (Vec, Vec)[3];
    private double[] _bend = [], _need = [];
    private double _off; // how far the edge is from its faces
    private Vec[] _points = [];

    internal void Sample(BodyWork work, int e)
    {
        var c = work.Body.Edges[e].Curve;
        _curve.Bind(c);
        var curved = false;
        for (var i = work.FirstUse[e]; i < work.FirstUse[e + 1]; i++) curved |= work.Grids[work.Uses[i].Face].U.Length > 0;
        if (c is { Degree: 1, Count: 2 } && !curved || Tiny(c)) { work.Cuts[e] = [_curve.Start, _curve.End]; work.Points[e] = [work.Ends[2 * e], work.Ends[2 * e + 1]]; return; }

        Measure(c, curved); _off = 0;
        for (var i = work.FirstUse[e]; i < work.FirstUse[e + 1]; i++)
            if (work.Grids[work.Uses[i].Face] is { U.Length: > 0 } grid) Follow(work.Body.Faces[work.Uses[i].Face].Surface, work.Uses[i].Trim, work.Body.Edges[e], grid);

        _steps.Begin(_at[0]);
        for (var i = 1; i < _at.Count; i++) if (_span[i] == _span[i - 1]) _steps.Cell(_at[i], _bend[i], _need[i]);
        _breaks.Sort();
        foreach (var at in _breaks) _steps.Break(at);
        _steps.Place(curved ? .9 * tolerance - _off : .96 * tolerance, _cuts);

        // The steps are a good guess. An edge may run unevenly, or leave its faces between two cuts when it is not exactly on them.
        var exact = Math.Max(_off, work.Body.Edges[e].Tolerance) < .05 * tolerance;
        for (var round = 0; Split(work, e, (curved ? FaceMesher.Allowed : .97) * tolerance, exact); round++)
            if (round == 12) throw new BadGeometry("an edge cannot be followed");

        var points = new Vec[_cuts.Count];
        for (var i = 0; i < points.Length; i++) points[i] = Cut(work, e, i);
        work.Cuts[e] = [.. _cuts]; work.Points[e] = points;
    }

    /// <summary>Halves every side that is too far from the edge, or from a face that the edge itself may be off. False when there was none.</summary>
    private bool Split(BodyWork work, int e, double allowed, bool exact)
    {
        _halves.Clear();
        var a = work.Ends[2 * e];
        for (var i = 1; i < _cuts.Count; i++)
        {
            var b = Cut(work, e, i);
            for (var k = 1; k <= 3; k++)
            {
                _curve.At(Part(i, k), 0);
                if ((_curve.P - OnSide(_curve.P, a, b)).Length > allowed) { _halves.Add(Part(i, 2)); break; }
            }
            a = b;
        }
        for (var u = work.FirstUse[e]; u < work.FirstUse[e + 1] && !exact; u++)
        {
            var (face, trim) = work.Uses[u];
            if (work.Grids[face].U.Length == 0) continue;
            _follower.Begin(work.Body.Faces[face].Surface, trim, work.Body.Edges[e]);
            for (var i = 0; i < _cuts.Count; i++)
            {
                for (var k = 1; k <= 3 && i > 0; k++)
                {
                    var at = Part(i, k); _curve.At(at, 0); _follower.Find(at, _curve.P);
                    _beside[k - 1] = (_follower.Surface, _follower.Normal);
                }
                var b = Cut(work, e, i); _follower.Find(_cuts[i], b);
                if (_follower.Loose) b = _follower.Surface; // as the face will have it
                foreach (var (surface, normal) in _beside)
                    if (i > 0 && Math.Abs(Vec.Dot(OnSide(surface, a, b) - surface, normal)) > allowed) { _halves.Add(Part(i, 2)); break; }
                a = b;
            }
        }
        if (_halves.Count == 0) return false;
        _cuts.AddRange(_halves); _cuts.Sort();
        var kept = 1; // more than one may have asked for the same
        for (var i = 1; i < _cuts.Count; i++) if (_cuts[i] > _cuts[kept - 1]) _cuts[kept++] = _cuts[i];
        _cuts.RemoveRange(kept, _cuts.Count - kept);
        return true;

        double Part(int i, int quarter) => _cuts[i - 1] + (_cuts[i] - _cuts[i - 1]) * quarter / 4;
    }

    /// <summary>The point at a cut. Ends are where the other edges have them.</summary>
    private Vec Cut(BodyWork work, int e, int i)
    {
        if (i == 0) return work.Ends[2 * e];
        if (i == _cuts.Count - 1) return work.Ends[2 * e + 1];
        _curve.At(_cuts[i], 0);
        return _curve.P;
    }

    /// <summary>The closest place on a straight side.</summary>
    private static Vec OnSide(Vec p, Vec a, Vec b)
    {
        var d = b - a; var square = Vec.Dot(d, d);
        return square > 0 ? a + d * Math.Clamp(Vec.Dot(p - a, d) / square, 0, 1) : a;
    }

    /// <summary>Nothing along this edge could be seen.</summary>
    private bool Tiny(CurveData c)
    {
        Vec At(int i) => new Vec(c.Points[4 * i], c.Points[4 * i + 1], c.Points[4 * i + 2]) * (1 / c.Points[4 * i + 3]);
        var first = At(0);
        for (var i = 1; i < c.Count; i++) if ((At(i) - first).Length > .01 * tolerance) return false;
        return true;
    }

    /// <summary>The bending of the curve itself. Each cell is stored with its end.</summary>
    private void Measure(CurveData c, bool curved)
    {
        _at.Clear(); _span.Clear(); _breaks.Clear();
        int spans = c.Count - c.Degree, parts = c.Degree;
        if (curved) parts = Math.Max(parts, (3 + spans) / spans);
        double last = _curve.Start; var lastSpan = -1;
        for (var s = c.Degree - 1; s < c.Count - 1; s++)
        {
            double a = c.Knots[s], b = c.Knots[s + 1];
            if (!(b > a)) continue;
            var isShort = b - a <= Spline.Least * (_curve.End - _curve.Start);
            // Within a knot nothing is looked at, so nothing may happen there.
            if (lastSpan < 0) lastSpan = s;
            for (var k = 0; k <= (isShort ? c.Degree : 0); k++)
            {
                _curve.At(a + (b - a) * k / c.Degree, 0, s); var p = _curve.P;
                _curve.At(last, 0, lastSpan);
                if (!((_curve.P - p).Length <= FaceGridMaker.Still * tolerance)) throw new BadGeometry("an edge jumps within a knot");
            }
            if (isShort) continue;
            for (var k = 0; k <= parts; k++) { _at.Add(k == parts ? b : a + (b - a) * k / parts); _span.Add(s); }
            last = b; lastSpan = s;
        }
        if (_bend.Length < _at.Count) { _bend = new double[2 * _at.Count]; _need = new double[2 * _at.Count]; _points = new Vec[2 * _at.Count]; }
        Vec before = default; double bendBefore = 0, jump = 0, turned = 0;
        for (var i = 0; i < _at.Count; i++)
        {
            _curve.At(_at[i], 2, _span[i]);
            Vec d = _curve.D; var length = d.Length; _points[i] = _curve.P;
            var bend = length > 0 ? Vec.Cross(_curve.DD, d).Length / length : _curve.DD.Length;
            _bend[i] = _need[i] = 0;
            if (i > 0)
            {
                var angle = FaceGridMaker.Angle(before, d);
                if (_span[i] != _span[i - 1])
                {
                    jump = length > 0 ? Vec.Cross(d - before, d).Length / length : 0; turned = angle;
                    var shorter = Math.Min(_at[i - 1] - _at[i - 1 - parts], _at[i + parts] - _at[i]);
                    if (FaceGridMaker.IsFold(angle, jump, shorter, tolerance)) { _breaks.Add(_at[i]); jump = turned = 0; }
                }
                else
                {
                    _bend[i] = Math.Max(bendBefore, bend) + jump / (_at[i] - _at[i - 1]);
                    _need[i] = (angle + turned) / FaceGridMaker.Turn;
                    jump = turned = 0;
                }
            }
            before = d; bendBefore = bend;
        }
    }

    /// <summary>How many steps of a face each cell crosses, and where the edge crosses a fold of that face.</summary>
    private void Follow(SurfaceData surface, TrimData trim, EdgeData edge, FaceGrid grid)
    {
        _follower.Begin(surface, trim, edge);
        double x = 0, y = 0, at = 0;
        for (var i = 0; i < _at.Count; i++)
        {
            if (i > 0 && _span[i] != _span[i - 1]) continue; // the same place
            _follower.Find(_at[i], _points[i]); _off = Math.Max(_off, _follower.Loose ? 0 : _follower.Off);
            double x1 = FaceGrid.ToSteps(grid.U, _follower.U), y1 = FaceGrid.ToSteps(grid.V, _follower.V), at1 = _follower.At;
            if (i > 0)
            {
                _need[i] = Math.Max(_need[i], Math.Max(Math.Abs(x1 - x), Math.Abs(y1 - y)) / Longest);
                Folds(grid.U, grid.FoldU, x, x1, true); Folds(grid.V, grid.FoldV, y, y1, false);
            }
            x = x1; y = y1; at = at1;

            void Folds(double[] lines, bool[] folds, double from, double to, bool inU)
            {
                int first = (int)Math.Floor(Math.Min(from, to) + 1e-6) + 1, last = (int)Math.Ceiling(Math.Max(from, to) - 1e-6) - 1;
                effort.Spend(Math.Max(0, last - first));
                for (var k = Math.Max(first, 0); k <= last && k < folds.Length; k++)
                {
                    if (!folds[k]) continue;
                    double lo = at, hi = at1;
                    for (var round = 0; round < 50; round++)
                    {
                        var mid = (lo + hi) / 2; var (u, v) = _follower.Trim(mid);
                        if ((inU ? u : v) < lines[k] == from < to) lo = mid; else hi = mid;
                    }
                    AddBreak(Closest(_follower.Point(lo), _at[i - 1], _at[i]));
                }
            }
        }
    }

    /// <summary>Folds of both faces and the edge often meet: one cut is enough there.</summary>
    private void AddBreak(double at)
    {
        _curve.At(at, 0); var p = _curve.P;
        effort.Spend(_breaks.Count / 4);
        foreach (var other in _breaks)
        {
            if (Math.Abs(other - at) >= .01 * (_curve.End - _curve.Start)) continue;
            _curve.At(other, 0);
            if (other == at || (_curve.P - p).Length < .1 * tolerance) return;
        }
        if (at > _curve.Start && at < _curve.End) _breaks.Add(at);
    }

    private double Closest(Vec point, double lo, double hi)
    {
        var t = (lo + hi) / 2;
        for (var round = 0; round < 20; round++)
        {
            _curve.At(t, 1);
            var square = Vec.Dot(_curve.D, _curve.D);
            if (square == 0) break;
            var next = Math.Clamp(t + Vec.Dot(point - _curve.P, _curve.D) / square, lo, hi);
            if (Math.Abs(next - t) <= 1e-12 * (_curve.End - _curve.Start)) break;
            t = next;
        }
        return t;
    }
}
