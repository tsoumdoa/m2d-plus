namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>Chooses the points along one edge after another, fine enough for the edge and the faces on both sides. For one thread.</summary>
internal sealed class EdgeSampler(double tolerance)
{
    /// <summary>How many steps of a face one side may be long.</summary>
    private const double Longest = 1.2;

    private readonly CurveEvaluator _curve = new();
    private readonly TrimFollower _follower = new(tolerance);
    private readonly Steps _steps = new();
    private readonly List<double> _at = [], _breaks = [], _cuts = [], _halves = [];
    private readonly List<int> _span = [];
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
            if (work.Grids[work.Uses[i].Face] is { U.Length: > 0 } grid) Follow(work.Body.Faces[work.Uses[i].Face].Surface, work.Uses[i].Trim, grid);

        _steps.Begin(_at[0]);
        for (var i = 1; i < _at.Count; i++) if (_span[i] == _span[i - 1]) _steps.Cell(_at[i], _bend[i], _need[i]);
        _breaks.Sort();
        foreach (var at in _breaks) _steps.Break(at);
        _steps.Place(curved ? .9 * tolerance - _off : .99 * tolerance, _cuts);

        // An edge that is not exactly on its faces may leave them between two cuts.
        var exact = Math.Max(_off, work.Body.Edges[e].Tolerance) < .05 * tolerance;
        for (var round = 0; round < 4 && !exact && Split(work, e); round++) { }

        var points = new Vec[_cuts.Count];
        points[0] = work.Ends[2 * e]; points[^1] = work.Ends[2 * e + 1];
        for (var i = 1; i < points.Length - 1; i++) { _curve.At(_cuts[i], 0); points[i] = _curve.P; }
        work.Cuts[e] = [.. _cuts]; work.Points[e] = points;
    }

    /// <summary>Halves every side whose middle is too far from a face. False when there was none.</summary>
    private bool Split(BodyWork work, int e)
    {
        _halves.Clear();
        for (var u = work.FirstUse[e]; u < work.FirstUse[e + 1]; u++)
        {
            var (face, trim) = work.Uses[u];
            if (work.Grids[face].U.Length == 0) continue;
            _follower.Begin(work.Body.Faces[face].Surface, trim, _curve.Start, _curve.End);
            Vec from = default;
            for (var i = 0; i < _cuts.Count; i++)
            {
                var half = i > 0 ? (_cuts[i - 1] + _cuts[i]) / 2 : 0;
                if (i > 0) { _curve.At(half, 0); _follower.Find(half, _curve.P); }
                Vec surface = _follower.Surface, normal = _follower.Normal;
                _curve.At(_cuts[i], 0); _follower.Find(_cuts[i], _curve.P);
                var to = FaceMesher.IsLoose(_follower.Off, tolerance) ? _follower.Surface : _curve.P; // as the face will have it
                if (i > 0 && Math.Abs(Vec.Dot((from + to) * .5 - surface, normal)) > FaceMesher.Allowed * tolerance) _halves.Add(half);
                from = to;
            }
        }
        if (_halves.Count == 0) return false;
        _cuts.AddRange(_halves); _cuts.Sort();
        for (var i = _cuts.Count - 1; i > 0; i--) if (_cuts[i] == _cuts[i - 1]) _cuts.RemoveAt(i); // both faces asked for it
        return true;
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
        int spans = c.Count - c.Degree, parts = c.Degree == 1 ? 1 : spans > 12 ? 2 : Math.Min(c.Degree, 4);
        if (curved) parts = Math.Max(parts, (3 + spans) / spans);
        for (var s = c.Degree - 1; s < c.Count - 1; s++)
        {
            double a = c.Knots[s], b = c.Knots[s + 1];
            if (!(b - a > Spline.Least * (_curve.End - _curve.Start))) continue;
            for (var k = 0; k <= parts; k++) { _at.Add(k == parts ? b : a + (b - a) * k / parts); _span.Add(s); }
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
    private void Follow(SurfaceData surface, TrimData trim, FaceGrid grid)
    {
        _follower.Begin(surface, trim, _curve.Start, _curve.End);
        double x = 0, y = 0, at = 0;
        for (var i = 0; i < _at.Count; i++)
        {
            if (i > 0 && _span[i] != _span[i - 1]) continue; // the same place
            _follower.Find(_at[i], _points[i]); _off = Math.Max(_off, Math.Min(_follower.Off, FaceMesher.Loose * tolerance));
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
        foreach (var other in _breaks) { _curve.At(other, 0); if (other == at || Math.Abs(other - at) < .01 * (_curve.End - _curve.Start) && (_curve.P - p).Length < .1 * tolerance) return; }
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
