namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>Finds where points of an edge lie on the trim of one face, one after another. For one thread.</summary>
internal sealed class TrimFollower(double tolerance, Effort effort)
{
    private readonly CurveEvaluator _trim = new(effort);
    private readonly SurfaceEvaluator _surface = new(effort);
    private readonly List<(double At, Vec Point)> _places = [];
    private TrimData _data = null!;
    private FaceGrid _grid = null!;
    private double _from, _to, _rate, _edgeStart, _edgeAt, _u, _v;

    /// <summary>The place looked at last: on the trim, in steps of the face, the surface there, and how far that is from the edge.</summary>
    internal double At, Off;
    internal double X => FaceGrid.ToSteps(_grid.U, _u);
    internal double Y => FaceGrid.ToSteps(_grid.V, _v);
    internal Vec Surface => _surface.P;

    /// <summary>Where an edge is further from the surface than this, the face uses its own surface instead. The gap to the neighbour is then
    /// the one that the model has.</summary>
    internal bool IsLoose => Off > Loose * tolerance;
    internal const double Loose = .75;

    internal void Begin(SurfaceData surface, TrimData trim, CurveData edge, FaceGrid grid)
    {
        _surface.Bind(surface); _trim.Bind(trim.Curve); _data = trim; _grid = grid; _places.Clear();
        (_from, _to) = trim.Reversed ? (_trim.End, _trim.Start) : (_trim.Start, _trim.End);
        At = _from; _edgeAt = _edgeStart = edge.Knots[edge.Degree - 1]; _rate = (_to - _from) / (edge.Knots[edge.Count - 1] - _edgeStart);
    }

    /// <summary>The very start or end of the trim, as the edge runs. The loop must close there.</summary>
    internal void End(bool first, Vec point) { At = first ? _from : _to; Off = (Point(At) - point).Length; }

    /// <summary>Points must come in the order of the edge.</summary>
    internal void Find(double edgeAt, Vec point)
    {
        // Trim and edge usually run in proportion, so that is the first guess.
        var guess = _edgeAt == _edgeStart ? _from + (edgeAt - _edgeStart) * _rate : At + (edgeAt - _edgeAt) * _rate;
        var s = Newton(guess, point);
        if (IsLoose) s = Newton(Nearest(point), point);
        At = s; _edgeAt = edgeAt;
    }

    /// <summary>Looks along all of the trim that is left.</summary>
    private double Nearest(Vec point)
    {
        var c = _data.Curve;
        if (_places.Count == 0)
        {
            for (var span = c.Degree - 1; span < c.Count - 1; span++)
                if (c.Knots[span + 1] > c.Knots[span]) { Add(c.Knots[span]); Between(c.Knots[span], X, Y, c.Knots[span + 1], 3); }
            if (_data.Reversed) _places.Reverse();
        }
        effort.Spend(_places.Count / 4);
        double lo = Math.Min(At, _to), hi = Math.Max(At, _to), best = double.MaxValue, s = At;
        foreach (var (at, place) in _places)
            if (at >= lo && at <= hi && (place - point).Length is var d && d < best) { best = d; s = at; }
        return s;

        void Add(double at) => _places.Add((at, Point(at)));

        // Halves three times, and on while two places are more than a step of the face apart.
        void Between(double a, double x, double y, double b, int halve)
        {
            Evaluate(b, 0); double x1 = X, y1 = Y, mid = (a + b) / 2;
            if (halve <= 0 && Math.Abs(x1 - x) <= 1 && Math.Abs(y1 - y) <= 1 || !(Math.Abs(mid - a) > 0) || !(Math.Abs(b - mid) > 0)) { Add(b); return; }
            Between(a, x, y, mid, halve - 1); Evaluate(mid, 0);
            Between(mid, X, Y, b, halve - 1);
        }
    }

    internal (double U, double V) Trim(double at) { _trim.At(at, 0); return (_trim.P.X, _trim.P.Y); }
    internal Vec Point(double at) { Evaluate(at, 0); return _surface.P; }

    private void Evaluate(double s, int order)
    {
        _trim.At(s, order); _u = _trim.P.X; _v = _trim.P.Y;
        _surface.At(Math.Clamp(_u, _surface.U0, _surface.U1), Math.Clamp(_v, _surface.V0, _surface.V1), order);
    }

    private double Newton(double s, Vec point)
    {
        double lo = Math.Min(At, _to), hi = Math.Max(At, _to), best = double.MaxValue, from = s, step = 0;
        s = Math.Clamp(s, lo, hi);
        for (var round = 0; ; round++)
        {
            Evaluate(s, 1);
            Vec off = point - _surface.P; Off = off.Length;
            if (Off > best && round < 24)
            {
                // Too far: the trim does not run evenly here.
                step /= 4; s = from + step;
                continue;
            }
            Vec along = _surface.Du * _trim.D.X + _surface.Dv * _trim.D.Y;
            double square = Vec.Dot(along, along), move = Vec.Dot(off, along);
            if (round >= 24 || square == 0 || Math.Abs(move) <= .01 * tolerance * Math.Sqrt(square)) return s;
            best = Off; from = s;
            s = Math.Clamp(s + move / square, lo, hi); step = s - from;
            if (step == 0) return s;
        }
    }
}
