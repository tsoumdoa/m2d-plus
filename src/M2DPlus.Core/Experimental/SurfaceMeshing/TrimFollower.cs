namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>Finds where points of an edge lie on the trim of one face, one after another. For one thread.</summary>
internal sealed class TrimFollower(double tolerance)
{
    private readonly CurveEvaluator _trim = new();
    private readonly SurfaceEvaluator _surface = new();
    private double _from, _to, _at, _rate, _edgeStart, _edgeAt;

    /// <summary>The place found last, the surface there, and how far that is from the edge.</summary>
    internal double U, V, Off;
    internal Vec Surface => _surface.P;

    internal Vec Normal { get { var n = Vec.Cross(_surface.Du, _surface.Dv); var area = n.Length; return area > 0 ? n * (1 / area) : default; } }

    /// <summary>The position on the trim found last.</summary>
    internal double At => _at;

    internal void Begin(SurfaceData surface, TrimData trim, double edgeStart, double edgeEnd)
    {
        _surface.Bind(surface); _trim.Bind(trim.Curve);
        (_from, _to) = trim.Reversed ? (_trim.End, _trim.Start) : (_trim.Start, _trim.End);
        _at = _from; _edgeAt = _edgeStart = edgeStart; _rate = (_to - _from) / (edgeEnd - edgeStart);
    }

    /// <summary>Points must come in the order of the edge.</summary>
    internal void Find(double edgeAt, Vec point)
    {
        // Trim and edge usually run in proportion, so that is the first guess.
        var guess = _edgeAt == _edgeStart ? _from + (edgeAt - _edgeStart) * _rate : _at + (edgeAt - _edgeAt) * _rate;
        var s = Newton(guess, point);
        if (Off > tolerance)
        {
            double best = double.MaxValue, start = s;
            const int tries = 64;
            for (var i = 0; i <= tries; i++)
            {
                var t = _at + (_to - _at) * i / tries;
                Evaluate(t, 0);
                var d = (_surface.P - point).Length;
                if (d < best) { best = d; start = t; }
            }
            s = Newton(start, point);
        }
        _at = s; _edgeAt = edgeAt;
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
