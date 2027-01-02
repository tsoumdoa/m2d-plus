using System.Runtime.InteropServices;
using M2DPlus.Core.Experimental.SurfaceMeshing;

namespace M2DPlus.Core.Experimental.SurfaceTracing;

/// <summary>A place on a surface.</summary>
internal readonly record struct Spot(double U, double V, Vec Point);

/// <summary>Where a cut starts or ends.</summary>
/// <param name="At">A corner on an edge, and the curve goes exactly there. Or a place on the border of the crop, close to where the curve meets it.</param>
/// <param name="Across">Square to that border. Zero at an edge.</param>
internal readonly record struct CutEnd(Vec At, Vec Across);

/// <summary>A curve on a surface. Some places on it are known, and it can be asked for more.</summary>
internal interface ITracedCurve
{
    /// <summary>A place on the curve about halfway between two others. False when none is found.</summary>
    /// <param name="isCrease">Whether the curve follows a crease there, straight in the parameters.</param>
    bool Between(in Spot a, in Spot b, bool isCrease, out Spot middle);

    /// <summary>The direction at the start or the end of a stretch, as seen from within it: there may be a corner. It may have any length,
    /// and has almost none where the curve has no direction of its own.</summary>
    Vec Direction(in Spot a, in Spot b, bool isCrease, bool atEnd);
}

/// <summary>
/// Turns the places on one traced curve after another into curves without corners: a line where the truth is straight, an arc where it is a
/// part of a circle, and cubic pieces elsewhere. A piece is as long as the tolerance allows, and has the true direction at both its ends. For one thread.
/// </summary>
internal sealed class CurveFitter(double tolerance, ITracedCurve traced)
{
    /// <summary>A stretch is halved this many times at most. That leaves a thousandth of a millimetre of ten metres.</summary>
    private const int Deepest = 23;

    /// <summary>How far a piece may be from the places that are looked at. Between them it can be a little further.</summary>
    private readonly double _allowed = .5 * tolerance;

    /// <summary>The cosine between two directions that are one. Less is a corner.</summary>
    internal const double Smooth = 1 - 5e-5;

    private struct Mark { internal Spot Spot; internal Vec Before, After; internal bool IsKnown; internal double Along; }

    private readonly List<Mark> _marks = []; // the given places, and one in the middle between each two
    private readonly List<Cubic> _pieces = [];
    private List<bool> _creases = null!;

    /// <param name="places">In order. A closed curve ends with the place where it starts.</param>
    /// <param name="creases">For each place but the last, whether the curve follows a crease to the next.</param>
    /// <param name="anyStart">It is closed, and may start at any of its places.</param>
    /// <returns>One after another, with a corner between each two. None when all places are the same.</returns>
    internal CurveData[] Fit(List<Spot> places, List<bool> creases, bool anyStart)
    {
        _marks.Clear(); _creases = creases;
        for (var i = 0; i < places.Count; i++)
        {
            if (i > 0) _marks.Add(Middle(places[i - 1], places[i], creases[i - 1]));
            _marks.Add(new() { Spot = places[i], IsKnown = true });
        }
        if ((Line(0, _marks.Count - 1) ?? Arc(0, _marks.Count - 1)) is { } whole) return [whole];

        var marks = CollectionsMarshal.AsSpan(_marks);
        for (var i = 0; i < marks.Length - 1; i += 2)
        {
            ref var a = ref marks[i]; ref var m = ref marks[i + 1]; ref var b = ref marks[i + 2];
            // A pole is two places in one. The curve has a corner there only when it goes on in another direction, as at the tip of a cone.
            (a.After, b.Before) = a.Spot.Point == b.Spot.Point ? (a.Before, a.Before) : Ways(a.Spot, m, b.Spot, creases[i / 2]);
            m.Along = a.Along + (m.IsKnown ? (m.Spot.Point - a.Spot.Point).Length : (b.Spot.Point - a.Spot.Point).Length / 2);
            b.Along = m.Along + (m.IsKnown ? (b.Spot.Point - m.Spot.Point).Length : (b.Spot.Point - a.Spot.Point).Length / 2);
        }
        var curves = new List<CurveData>();
        for (int i = 2, from = 0; i < marks.Length; i += 2)
        {
            if (i < marks.Length - 1 && Vec.Dot(marks[i].Before, marks[i].After) >= Smooth) continue;
            // Best at a corner, when it has one.
            if (anyStart && i < marks.Length - 1 && Vec.Dot(marks[^1].Before, marks[0].After) >= Smooth) return Fit([.. places[(i / 2)..^1], .. places[..(i / 2 + 1)]], [.. creases[(i / 2)..^1], .. creases[..(i / 2)], false], false);
            if ((Line(from, i) ?? Arc(from, i) ?? Pieces(from, i)) is { } curve) curves.Add(curve);
            from = i;
        }
        return [.. curves];
    }

    private CurveData? Line(int from, int to)
    {
        Vec a = _marks[from].Spot.Point, b = _marks[to].Spot.Point, d = b - a; var square = Vec.Dot(d, d);
        if (!(square > 0)) return null;
        foreach (ref readonly var mark in CollectionsMarshal.AsSpan(_marks)[from..to])
            if (mark.IsKnown && (a + d * Math.Clamp(Vec.Dot(mark.Spot.Point - a, d) / square, 0, 1) - mark.Spot.Point).Length > _allowed) return null;
        return Line(a, b);
    }

    internal static CurveData Line(Vec a, Vec b) => new(3, 1, [0, (b - a).Length], [a.X, a.Y, a.Z, 1, b.X, b.Y, b.Z, 1]);

    /// <summary>The arc through all places, when they are much closer to it than they have to be. It must go the right way in the middle of each two as well:
    /// any three places are on some circle.</summary>
    private CurveData? Arc(int from, int to)
    {
        Vec first = _marks[from].Spot.Point, last = _marks[to].Spot.Point; var isClosed = first == last; var near = .1 * tolerance;
        Vec Mark(double part) { var i = from + (int)(part * (to - from)); while (!_marks[i].IsKnown) i--; return _marks[i].Spot.Point; }
        if (!Circle(first, Mark(isClosed ? 1 / 3d : .5), isClosed ? Mark(2 / 3d) : last, out var centre, out var axis)) return null;
        Vec before = first - centre; var radius = before.Length;
        for (var i = from + 1; i <= to; i++)
        {
            if (!_marks[i].IsKnown) { if (_marks[i - 1].Spot.Point == _marks[i + 1].Spot.Point) continue; return null; }
            var at = _marks[i].Spot.Point - centre; var way = Vec.Cross(axis, at); var step = (at - before).Length;
            if (Math.Abs(Vec.Dot(at, axis)) > near || Math.Abs(at.Length - radius) > near || Vec.Dot(way, at - before) < -near * radius) return null;
            if (i % 2 == 1 && (Vec.Dot(way, _marks[i].After) < 0 || Vec.Cross(way, _marks[i].After).Length * step > 4 * near * radius)) return null;
            before = at;
        }
        return Arc(first, last, centre, axis);
    }

    /// <param name="axis">The circle runs anticlockwise around it, from a to b to c.</param>
    private static bool Circle(Vec a, Vec b, Vec c, out Vec centre, out Vec axis)
    {
        Vec u = b - a, v = c - a, n = Vec.Cross(u, v); var square = Vec.Dot(n, n);
        centre = a + (Vec.Cross(n, u) * Vec.Dot(v, v) + Vec.Cross(v, n) * Vec.Dot(u, u)) * (.5 / square); axis = Unit(n);
        return double.IsFinite(centre.Length);
    }

    /// <summary>In pieces of a quarter at most.</summary>
    private static CurveData Arc(Vec from, Vec to, Vec centre, Vec axis)
    {
        Vec x = from - centre, y = Vec.Cross(axis, x); var angle = from == to ? 2 * Math.PI : Math.Atan2(Vec.Dot(to - centre, y), Vec.Dot(to - centre, x)); if (angle <= 0) angle += 2 * Math.PI;
        var count = (int)Math.Ceiling(angle / (Math.PI / 2) - 1e-9); double step = angle / count, weight = Math.Cos(step / 2), length = step * x.Length; var points = new double[4 * (2 * count + 1)]; var knots = new double[2 * count + 2];
        for (var i = 0; i <= 2 * count; i++)
        {
            var (sin, cos) = Math.SinCos(i * step / 2); var w = i % 2 == 0 ? 1 : weight; // between two places lies the corner of their tangents
            var p = i == 0 ? from : i == 2 * count ? to : centre * w + x * cos + y * sin;
            (points[4 * i], points[4 * i + 1], points[4 * i + 2], points[4 * i + 3]) = (p.X, p.Y, p.Z, w);
        }
        for (var i = 0; i < knots.Length; i++) knots[i] = i / 2 * length;
        return new(3, 2, knots, points);
    }

    /// <summary>The edges of a model are never quite on its surfaces. The ends of a traced curve go to the edges, and take along what lies next to them, so
    /// that it leaves the surface smoothly. An arc stays an arc.</summary>
    /// <param name="from">Null where it does not end at an edge.</param>
    internal static void End(CurveData[] curves, Vec? from, Vec? to)
    {
        if (curves.Length == 0) return;
        curves[0] = Ended(curves[0], from, curves.Length == 1 ? to : null);
        if (curves.Length > 1) curves[^1] = Ended(curves[^1], null, to);
    }

    private static CurveData Ended(CurveData curve, Vec? from, Vec? to)
    {
        var points = curve.Points; var last = curve.Count - 1;
        if (curve.Degree == 2)
        {
            // Three places make a circle: both ends and the middle, or the end and two others when it is closed.
            Vec a = from ?? At(0), c = to ?? At(last); var k = last / 4 * 2; var isClosed = a == c;
            var b = isClosed ? At(2) : (At(k) + At(k + 1) + At(k + 1) + At(k + 2)) * (1 / (2 + 2 * points[4 * k + 7]));
            return Circle(a, b, isClosed ? At(last - 2) : c, out var centre, out var axis) ? Arc(a, c, centre, axis) : curve;
        }
        if (from is { } start) Move(0, 1, start);
        if (to is { } end) Move(last, last - 1, end);
        return curve;

        void Move(int end, int handle, Vec to)
        {
            if (curve.Degree > 1) Put(handle, At(handle) + to - At(end));
            Put(end, to);
        }
        Vec At(int i) => new(points[4 * i], points[4 * i + 1], points[4 * i + 2]);
        void Put(int i, Vec p) { points[4 * i] = p.X; points[4 * i + 1] = p.Y; points[4 * i + 2] = p.Z; }
    }

    /// <summary>Goes from one mark to another in pieces that reach as far as they fit.</summary>
    private CurveData? Pieces(int from, int to)
    {
        _pieces.Clear();
        for (int end; from < to; from = end)
        {
            Cubic? longest = null; end = from + 2;
            for (int at = to, beyond = to + 2; beyond - end > 2; at = end + (beyond - end) / 4 * 2)
                if (Piece(from, at) is { } piece) (longest, end) = (piece, at); else beyond = at;
            if (longest is { } found) Add(found); else Stretch(_marks[from].Spot, _marks[from + 1], _marks[end].Spot, _creases[from / 2], 0);
        }
        return _pieces.Count > 0 ? Joined() : null;
    }

    /// <summary>One curve of all pieces. Where two go on in the same direction their handles say where they meet, and the place itself needs no point.</summary>
    private CurveData Joined()
    {
        var points = new List<double>(8 * _pieces.Count + 8); var knots = new List<double>(2 * _pieces.Count + 4); double at = 0, size = Size(_pieces[0]);
        void Write(Vec p) { points.Add(p.X); points.Add(p.Y); points.Add(p.Z); points.Add(1); }
        void Knot(int times) { for (; times > 0; times--) knots.Add(at); }
        Write(_pieces[0].A); Knot(3);
        for (var i = 0; i < _pieces.Count; i++)
        {
            var piece = _pieces[i]; Write(piece.B); Write(piece.C); at += size; if (i == _pieces.Count - 1) { Write(piece.D); Knot(3); break; }
            var next = _pieces[i + 1]; Vec before = piece.D - piece.C, after = next.B - next.A; double a = before.Length, b = after.Length;
            if (a > 0 && b > 0 && Vec.Dot(before, after) > 0 && Vec.Cross(before, after).Length <= 1e-4 * tolerance * (a + b)) { Knot(2); size *= b / a; } else { Write(piece.D); Knot(3); size = Size(next); }
        }
        return new(3, 3, [.. knots], [.. points]);

        // Close to its length, so that parameters run evenly.
        static double Size(in Cubic p) => (2 * (p.D - p.A).Length + (p.B - p.A).Length + (p.C - p.B).Length + (p.D - p.C).Length) / 3;
    }

    /// <summary>The piece from one mark to another, or null when it does not fit.</summary>
    private Cubic? Piece(int from, int to)
    {
        var piece = Closest(from, to); var marks = CollectionsMarshal.AsSpan(_marks); double start = marks[from].Along, length = marks[to].Along - start;
        for (var i = from + 1; i < to; i++)
        {
            ref readonly var m = ref marks[i];
            if (!Passes(piece, m, (m.Along - start) / length, Math.Max(m.Along - marks[i - 1].Along, marks[i + 1].Along - m.Along))) return null;
        }
        return piece;
    }

    /// <summary>Of all pieces with the right ends and directions the one that comes closest to the places in between, or to some of them when they are
    /// many.</summary>
    private Cubic Closest(int from, int to)
    {
        const int Most = 16; var marks = CollectionsMarshal.AsSpan(_marks); ref readonly var a = ref marks[from]; ref readonly var b = ref marks[to];
        Vec p = a.Spot.Point, u = a.After, q = b.Spot.Point, v = b.Before; var piece = Cubic.Arc(p, u, q, v); double length = (q - p).Length, same = Vec.Dot(u, v);
        var count = Math.Min(Most, to - from - 1); Span<double> at = stackalloc double[Most]; int Mark(int k) => from + 1 + k * (to - from - 1) / count;
        for (var k = 0; k < count; k++) at[k] = (marks[Mark(k)].Along - a.Along) / (b.Along - a.Along);
        for (var round = 0; round < 4; round++)
        {
            double uu = 0, uv = 0, vv = 0, x = 0, y = 0;
            for (var k = 0; k < count; k++)
            {
                ref readonly var m = ref marks[Mark(k)]; if (!m.IsKnown) continue;
                double t = at[k], s = 1 - t, g = 3 * s * s * t, h = 3 * s * t * t; var rest = m.Spot.Point - p * (s * s * s + g) - q * (t * t * t + h);
                uu += g * g; uv -= g * h * same; vv += h * h; x += g * Vec.Dot(rest, u); y -= h * Vec.Dot(rest, v);
            }
            double size = uu * vv - uv * uv, first = (x * vv - y * uv) / size, last = (y * uu - x * uv) / size;
            if (!(first > 0 && last > 0 && first < 2 * length && last < 2 * length)) break;
            piece = new(p, p + u * first, q - v * last, q);
            for (var k = 0; k < count; k++) { var slope = piece.Slope(at[k]); at[k] = Math.Clamp(at[k] - Vec.Dot(piece.At(at[k]) - marks[Mark(k)].Spot.Point, slope) / Vec.Dot(slope, slope), 0, 1); }
        }
        return piece;
    }

    /// <summary>Halves the way between two places until the pieces fit.</summary>
    private void Stretch(in Spot a, in Mark middle, in Spot b, bool isCrease, int depth)
    {
        var (atA, atB) = Ways(a, middle, b, isCrease); var piece = Cubic.Arc(a.Point, atA, b.Point, atB); var length = (b.Point - a.Point).Length;
        if (!middle.IsKnown || length <= tolerance || depth == Deepest || Passes(piece, middle, .5, length / 2)) { Add(piece); return; }
        Stretch(a, Middle(a, middle.Spot, isCrease), middle.Spot, isCrease, depth + 1);
        Stretch(middle.Spot, Middle(middle.Spot, b, isCrease), b, isCrease, depth + 1);
    }

    private Mark Middle(in Spot a, in Spot b, bool isCrease)
    {
        if (a.Point == b.Point) return default;
        var known = traced.Between(a, b, isCrease, out var m); var way = known ? Unit(traced.Direction(m, b, isCrease, false)) : default;
        return new() { Spot = m, IsKnown = known, Before = way, After = way };
    }

    /// <summary>The directions at both ends of a stretch. It is straight when there is no place in its middle.</summary>
    private (Vec AtA, Vec AtB) Ways(in Spot a, in Mark middle, in Spot b, bool isCrease)
    {
        var chord = Unit(b.Point - a.Point);
        if (!middle.IsKnown) return (chord, chord);
        Vec atA = traced.Direction(a, b, isCrease, false), atB = traced.Direction(a, b, isCrease, true);
        double sizeA = atA.Length, sizeB = atB.Length;
        // There is none at a pole and where two curves cross, and where two of them end in one corner it may be that of the other, which runs back.
        bool isA = sizeA > 1e-3 * sizeB && Vec.Dot(chord, atA) >= 0, isB = sizeB > 1e-3 * sizeA && Vec.Dot(chord, atB) >= 0;
        if (!isA && !isB) return (chord, chord);
        // An arc leaves its chord by the same angle at both ends.
        if (!isA) atA = chord * (2 * Vec.Dot(chord, atB)) - atB; else if (!isB) atB = chord * (2 * Vec.Dot(chord, atA)) - atA;
        return (Unit(atA), Unit(atB));
    }

    private static Vec Unit(Vec a) => a.Length is var length && length > 0 ? a * (1 / length) : default;

    /// <summary>Whether a piece goes through a place, and in the right direction, without which it could leave the curve before the next place.</summary>
    private bool Passes(in Cubic piece, in Mark mark, double t, double spacing)
    {
        if (!mark.IsKnown) return true;
        var point = mark.Spot.Point;
        for (var round = 0; round < 8; round++)
        {
            Vec off = piece.At(t) - point, slope = piece.Slope(t);
            var step = Vec.Dot(off, slope) / Vec.Dot(slope, slope);
            if (!double.IsFinite(step)) break;
            var next = Math.Clamp(t - step, 0, 1);
            if (Math.Abs(next - t) < 1e-9) break;
            t = next;
        }
        if (!((piece.At(t) - point).Length <= _allowed)) return false;
        var along = piece.Slope(t);
        return Vec.Dot(along, mark.After) >= 0 && Vec.Cross(along, mark.After).Length * spacing <= 4 * _allowed * along.Length;
    }

    private void Add(in Cubic piece) { if (piece.A != piece.D) _pieces.Add(piece); }

    /// <summary>A cubic piece from A to D. The way from A to B is its direction at the start, and from C to D at the end.</summary>
    private readonly record struct Cubic(Vec A, Vec B, Vec C, Vec D)
    {
        /// <summary>With handles of the right length for an arc of a circle.</summary>
        internal static Cubic Arc(Vec a, Vec atA, Vec d, Vec atD)
        {
            var chord = d - a; var length = chord.Length; var cos = length > 0 ? Math.Max(0, Vec.Dot(atA + atD, chord) / (2 * length)) : 1;
            var handle = 2 * length / (3 * (1 + cos)); return new(a, a + atA * handle, d - atD * handle, d);
        }

        internal Vec At(double t) { var s = 1 - t; return A * (s * s * s) + B * (3 * s * s * t) + C * (3 * s * t * t) + D * (t * t * t); }
        internal Vec Slope(double t) { var s = 1 - t; return (B - A) * (3 * s * s) + (C - B) * (6 * s * t) + (D - C) * (3 * t * t); }
    }
}
