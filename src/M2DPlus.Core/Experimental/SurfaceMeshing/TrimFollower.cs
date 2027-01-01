namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>Finds where points of an edge lie on the trim of one face, one after another. For one thread.</summary>
internal sealed class TrimFollower(double tolerance, Effort effort)
{
    private readonly CurveEvaluator _trim = new(effort);
    private readonly SurfaceEvaluator _surface = new(effort);
    private readonly List<(double At, Vec Point)> _places = [];
    private TrimData _data = null!;
    private double _from, _to, _at, _rate, _edgeStart, _edgeAt, _stated;

    /// <summary>The place found last, the surface there, and how far that is from the edge.</summary>
    internal double U, V, Off;
    internal Vec Surface => _surface.P;
    internal bool Loose;

    internal Vec Normal { get { var n = Vec.Cross(_surface.Du, _surface.Dv); var area = n.Length; return area > 0 ? n * (1 / area) : default; } }

    /// <summary>The position on the trim found last.</summary>
    internal double At => _at;

    /// <summary>Whether an edge is so far from the surface that the face uses its own surface instead. The gap to the neighbour is then
    /// the one that the model has. The edge must say that it is about this far off, or the place found is the wrong one. (Rhino states what it
    /// saw at a few places. That is up to half of the most.)</summary>
    internal static bool IsLoose(double off, double stated, double tolerance)
    {
        if (off <= .75 * tolerance) return false;
        if (!(off <= 2 * stated + tolerance)) throw new BadGeometry("an edge is not where its face ends");
        return true;
    }

    internal void Begin(SurfaceData surface, TrimData trim, EdgeData edge)
    {
        _surface.Bind(surface); _trim.Bind(trim.Curve); _data = trim; _places.Clear();
        (_from, _to) = trim.Reversed ? (_trim.End, _trim.Start) : (_trim.Start, _trim.End);
        var c = edge.Curve; _stated = edge.Tolerance;
        _at = _from; _edgeAt = _edgeStart = c.Knots[c.Degree - 1]; _rate = (_to - _from) / (c.Knots[c.Count - 1] - _edgeStart);
    }

    /// <summary>Points must come in the order of the edge.</summary>
    internal void Find(double edgeAt, Vec point)
    {
        // Trim and edge usually run in proportion, so that is the first guess.
        var guess = _edgeAt == _edgeStart ? _from + (edgeAt - _edgeStart) * _rate : _at + (edgeAt - _edgeAt) * _rate;
        var s = Newton(guess, point);
        if (Off > .75 * tolerance) s = Newton(Nearest(s, point), point);
        Loose = IsLoose(Off, _stated, tolerance);
        _at = s; _edgeAt = edgeAt;
    }

    /// <summary>Looks along all of the trim that is left.</summary>
    private double Nearest(double s, Vec point)
    {
        var c = _data.Curve;
        if (_places.Count == 0)
        {
            var parts = Math.Max(8, 64 / (c.Count - c.Degree));
            for (var span = c.Degree - 1; span < c.Count - 1; span++)
                for (var k = 0; k <= parts && c.Knots[span + 1] > c.Knots[span]; k++)
                {
                    var at = c.Knots[span] + (c.Knots[span + 1] - c.Knots[span]) * k / parts;
                    Evaluate(at, 0); _places.Add((at, _surface.P));
                }
            if (_data.Reversed) _places.Reverse();
        }
        effort.Spend(_places.Count / 4);
        double lo = Math.Min(_at, _to), hi = Math.Max(_at, _to), best = Off;
        foreach (var (at, place) in _places)
            if (at >= lo && at <= hi && (place - point).Length is var d && d < best) { best = d; s = at; }
        return s;
    }

    internal (double U, double V) Trim(double at) { _trim.At(at, 0); return (_trim.P.X, _trim.P.Y); }
    internal Vec Point(double at) { Evaluate(at, 0); return _surface.P; }

    private void Evaluate(double s, int order)
    {
        _trim.At(s, order); U = _trim.P.X; V = _trim.P.Y;
        _surface.At(Math.Clamp(U, _surface.U0, _surface.U1), Math.Clamp(V, _surface.V0, _surface.V1), order);
    }

    private double Newton(double s, Vec point)
    {
        double lo = Math.Min(_at, _to), hi = Math.Max(_at, _to), best = double.MaxValue, from = s, step = 0;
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
