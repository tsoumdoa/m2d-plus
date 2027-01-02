using System.Runtime.InteropServices;
using M2DPlus.Core.Experimental.SurfaceMeshing;

namespace M2DPlus.Core.Experimental.SurfaceTracing;

/// <summary>A way over a face, and the crossings with the boundary where it starts and ends. Those are -1 when it is closed, or ends inside
/// the face.</summary>
/// <param name="Curves">One after another, with a corner between each two. None when all of it is in one place.</param>
internal readonly record struct Traced(CurveData[] Curves, int From, int To);

/// <summary>Where a curve crosses the boundary of a face.</summary>
/// <param name="Trim">The number of the trim in the face, when the trims of all loops are counted in order.</param>
/// <param name="Side">The side of the triangles there, counted along the trim.</param>
/// <param name="After">The colour of the next corner along the trim.</param>
internal readonly record struct Crossing(int Trim, int Side, sbyte After, Spot Spot);

/// <summary>
/// Follows a value on one face after another to where it is zero: the cosine between normal and view gives the outline, the height over a
/// plane gives a cut. For one thread.
///
/// Each corner of the triangles is on one side or the other, and an outline runs through the triangles between them. Which place follows
/// which is known from that, never from distances. Every place is then found on the true surface, and on the true trim where the outline
/// leaves the face. The places of a cut are known already: all faces of an object share them.
/// </summary>
internal sealed class FaceTracer : ITracedCurve
{
    /// <summary>Up to this cosine a surface is seen edge-on. In real models rounding gives less than a thousandth of it. An outline that is
    /// off by this angle lies beside the true one by half its square times the radius, which is nothing.</summary>
    internal const double EdgeOn = 1e-6;

    /// <summary>How far a place is moved into a triangle or a stretch to be seen from within it, as a part of the way. A pole has no
    /// normal, and a crease has two.</summary>
    private const double Hair = 1e-6;

    /// <summary>A side of the triangles that a curve crosses.</summary>
    private struct Node
    {
        /// <summary>The corner above zero, the other one, and the third corner of a triangle there.</summary>
        internal int Above, Below, Third;
        internal int Next, Previous, Crossing;
        internal bool IsBorder, IsFound, IsDone;
        internal Spot Spot;
    }

    private readonly double _tolerance;
    private readonly SurfaceEvaluator _surface;
    private readonly CurveEvaluator _trim;
    private readonly CurveFitter _fitter;
    private readonly Func<double, double> _along, _alongTrim;
    private readonly Dictionary<(int, int), int> _sides = [];
    private readonly List<Node> _nodes = [];
    private readonly List<int> _loose = [], _edges = []; // the second one holds the edge of each trim
    private readonly List<Spot> _places = [];
    private readonly List<bool> _creases = []; // for each place, whether the curve follows a crease to the next
    private FaceData _face = null!;
    private FaceMesh _mesh = null!;
    private sbyte[] _colours = [];
    private byte[] _seen = [];
    private Vec _direction, _origin;
    private bool _isPlane, _isBorder; // what is followed at the moment; neither for a fold
    private bool _isTurned;
    private double _fromU, _fromV, _alongU, _alongV, _sign, _enough;

    /// <summary>What was found on the last face.</summary>
    internal readonly List<Traced> Found = [];
    internal readonly List<Crossing> Crossings = [];

    /// <summary>For each corner of the triangles 1 or -1, the side it is on, or 0 in a part that is seen edge-on.</summary>
    internal Span<sbyte> Colours => _colours.AsSpan(0, _mesh.Parameters.Length / 2);

    /// <param name="tolerance">How far a curve may be from the true one.</param>
    internal FaceTracer(double tolerance, Effort effort)
    {
        _tolerance = tolerance; _surface = new(effort); _trim = new(effort); _fitter = new(tolerance, this);
        _along = s => _sign * Value(_fromU + s * _alongU, _fromV + s * _alongV);
        _alongTrim = s => { _trim.At(s, 0); var p = _trim.P; return Value(p.X + Hair * _alongU, p.Y + Hair * _alongV); };
    }

    /// <summary>The next face. It must not be flat.</summary>
    /// <param name="mesh">Its triangles. The points are not needed.</param>
    /// <param name="isTurned">They go round the other way than the mesher made them.</param>
    internal void Bind(FaceData face, FaceMesh mesh, bool isTurned = false)
    {
        _face = face; _mesh = mesh; _isTurned = isTurned; _surface.Bind(face.Surface);
        var count = mesh.Parameters.Length / 2;
        if (_colours.Length < count) { _colours = new sbyte[2 * count]; _seen = new byte[2 * count]; }
        Found.Clear(); Crossings.Clear();
    }

    /// <summary>One way of a plane through the face.</summary>
    /// <param name="way">Places that it passes, in order. Each is in the plane, or as far beside it as the edges of the model are beside its surfaces.</param>
    /// <param name="from">Where it starts, on the way from the first place to the second, and where it ends, from the last but one to the last. Null when
    /// it is closed.</param>
    internal CurveData[] Cut(Vec origin, Vec normal, List<(double U, double V)> way, CutEnd? from, CutEnd? to)
    {
        _isPlane = true; _isBorder = false; _origin = origin; _direction = normal; _enough = 1e-6 * _tolerance; _places.Clear(); _creases.Clear();
        AddPlace(from is { } start ? Beside(way[0], way[1], start) : ToPlane(On(way[0].U, way[0].V)), true);
        for (var i = 1; i < (to is null ? way.Count : way.Count - 1); i++) AddPlace(ToPlane(On(way[i].U, way[i].V)), false);
        AddPlace(to is { } end ? Beside(way[^1], way[^2], end) : _places[0], true);
        if (_places.Count < 2) return [];
        // The height has to rise to the right of the curve. On a long stretch there is no doubt about it.
        double longest = -1; var ahead = 0d;
        for (var i = 1; i < _places.Count; i++)
        {
            Spot a = _places[i - 1], b = _places[i]; var length = (b.Point - a.Point).Length; if (length <= longest) continue;
            longest = length; ahead = Ahead(a, b, false) + Ahead(a, b, true);
        }
        if (ahead < 0) _direction *= -1;
        // Beside a loose edge the first places may be in the wrong order. Those behind the end are left out: the way there runs against the
        // curve at both its ends, and the next one leads back. At one end only, the curve turns around in between.
        if (from is not null) while (_places.Count > 2 && IsBehind(_places[0], _places[1]) && TurnsBack(1)) { _places.RemoveAt(1); _creases.RemoveAt(1); }
        if (to is not null) while (_places.Count > 2 && IsBehind(_places[^2], _places[^1]) && TurnsBack(_places.Count - 2)) { _places.RemoveAt(_places.Count - 2); _creases.RemoveAt(_creases.Count - 2); }
        var curves = Curves(from is null); CurveFitter.End(curves, AtEdge(from), AtEdge(to)); return curves;

        static Vec? AtEdge(CutEnd? end) => end is { } e && e.Across == default ? e.At : null;
    }

    /// <summary>The place of a cut where it ends.</summary>
    /// <param name="a">It is close to this place, or on the way from there to <paramref name="b"/>.</param>
    private Spot Beside((double U, double V) a, (double U, double V) b, CutEnd end)
    {
        Vec start = On(a.U, a.V).Point, way = On(b.U, b.V).Point - start; var part = way == default ? 0 : Math.Clamp(Vec.Dot(end.At - start, way) / Vec.Dot(way, way), 0, 1);
        var near = Next(ToPlane(On(a.U + part * (b.U - a.U), a.V + part * (b.V - a.V))), default); if (end.Across == default) return near;
        // A curve that hardly reaches the border of the crop need not meet it.
        var on = Next(near, end.Across); return Math.Abs(Vec.Dot(on.Point - end.At, end.Across)) <= .001 * _tolerance && (on.Point - near.Point).Length <= way.Length ? on : near;

        // Follows the curve until it is next to the place, or until it is in line with it.
        Spot Next(Spot spot, Vec across)
        {
            for (var round = 0; round < 10; round++)
            {
                At(spot.U, spot.V, 1); Vec su = _surface.Du, sv = _surface.Dv; double inU = Vec.Dot(su, _direction), inV = Vec.Dot(sv, _direction); var along = sv * inU - su * inV; var to = across == default ? along : across;
                var step = Vec.Dot(end.At - spot.Point, to) / Vec.Dot(along, to); if (!(Math.Abs(step) * along.Length > _enough) || double.IsInfinity(step)) break;
                spot = ToPlane(On(spot.U - step * inV, spot.V + step * inU));
            }
            return spot;
        }
    }

    /// <summary>Sets the colours and follows the outline.</summary>
    /// <param name="view">Of length 1.</param>
    internal void Outline(Vec view)
    {
        _isPlane = _isBorder = false; _direction = view; _enough = 1e-12;
        if (Look()) Trace();
    }

    // ---- Which side each corner is on -----------------------------------------------------------------------------------------------------

    /// <summary>False when the whole face shows the same side.</summary>
    private bool Look()
    {
        int boundary = _mesh.Trims[^1], count = _mesh.Parameters.Length / 2; var p = _mesh.Parameters; var seen = _seen.AsSpan(0, count);
        seen.Clear();
        foreach (var triangles in (ReadOnlySpan<int[]>)[_mesh.Triangles, _mesh.AtPoles])
            for (var t = 0; t < triangles.Length; t += 3)
            {
                int a = triangles[t], b = triangles[t + 1], c = triangles[t + 2];
                if (a >= boundary && b >= boundary && c >= boundary) continue;
                double u = (p[2 * a] + p[2 * b] + p[2 * c]) / 3, v = (p[2 * a + 1] + p[2 * b + 1] + p[2 * c + 1]) / 3;
                foreach (var i in (ReadOnlySpan<int>)[a, b, c])
                    if (i < boundary && seen[i] == 0) { seen[i] = 1; _colours[i] = Side(Value(p[2 * i] + Hair * (u - p[2 * i]), p[2 * i + 1] + Hair * (v - p[2 * i + 1]))); }
            }
        for (var i = 0; i < count; i++) if (seen[i] == 0) _colours[i] = Side(Value(p[2 * i], p[2 * i + 1]));
        int above = Colours.Count((sbyte)1), zero = Colours.Count((sbyte)0);
        if (zero == count || zero == 0 && (above == 0 || above == count)) return false;
        if (zero > 0) Settle();
        return true;

        static sbyte Side(double cosine) => cosine > EdgeOn ? (sbyte)1 : cosine < -EdgeOn ? (sbyte)-1 : (sbyte)0;
    }

    /// <summary>Only a corner of a part that is seen edge-on keeps the colour 0. Where the surface touches the view and turns back, all
    /// neighbours of a corner are on one side, and it goes with them, so that no curve runs there. Otherwise it is on the outline or close to
    /// it, and its own value decides.</summary>
    private void Settle()
    {
        const byte Above = 1, Below = 2, Flat = 4;
        var p = _mesh.Parameters; var seen = _seen.AsSpan(0, p.Length / 2); seen.Clear();
        foreach (var triangles in (ReadOnlySpan<int[]>)[_mesh.Triangles, _mesh.AtPoles])
            for (var t = 0; t < triangles.Length; t += 3)
            {
                int a = triangles[t], b = triangles[t + 1], c = triangles[t + 2], x = _colours[a], y = _colours[b], z = _colours[c];
                if (x != 0 && y != 0 && z != 0) continue;
                var sides = (x > 0 || y > 0 || z > 0 ? Above : 0) | (x < 0 || y < 0 || z < 0 ? Below : 0);
                if (sides == 0)
                {
                    var middle = Value((p[2 * a] + p[2 * b] + p[2 * c]) / 3, (p[2 * a + 1] + p[2 * b + 1] + p[2 * c + 1]) / 3);
                    sides = middle > EdgeOn ? Above : middle < -EdgeOn ? Below : Flat;
                }
                seen[a] |= (byte)sides; seen[b] |= (byte)sides; seen[c] |= (byte)sides;
            }
        for (var i = 0; i < seen.Length; i++)
            if (_colours[i] == 0 && (seen[i] & Flat) == 0) _colours[i] = seen[i] == Above || seen[i] != Below && Value(p[2 * i], p[2 * i + 1]) > 0 ? (sbyte)1 : (sbyte)-1;
    }

    // ---- From corners to curves -----------------------------------------------------------------------------------------------------------

    private void Trace()
    {
        _sides.Clear(); _nodes.Clear();
        Link(_mesh.Triangles); Link(_mesh.AtPoles);
        Cross();
        var nodes = CollectionsMarshal.AsSpan(_nodes);
        foreach (ref var node in nodes) if (!node.IsFound) Find(ref node);
        GoOn(nodes);
        for (var i = 0; i < nodes.Length; i++) if (nodes[i].Previous < 0) Follow(i);
        for (var i = 0; i < nodes.Length; i++) if (!nodes[i].IsDone) Follow(i);
    }

    /// <summary>Where the colours of a triangle differ, a curve goes through it, with the side above zero on its right.</summary>
    private void Link(int[] triangles)
    {
        for (var t = 0; t < triangles.Length; t += 3)
        {
            int a = triangles[t], b = triangles[t + (_isTurned ? 2 : 1)], c = triangles[t + (_isTurned ? 1 : 2)], x = _colours[a], y = _colours[b], z = _colours[c];
            if (x == y && y == z) continue;
            // First comes the corner that is alone on its side, or the one of the part that is seen edge-on when all are different.
            while (y != z && (x != 0 || y + z != 0)) (a, b, c, x, y, z) = (b, c, a, y, z, x);
            int from = Side(a, b, c), to = Side(c, a, b);
            if (x > 0 || x != 0 && y == 0) (from, to) = (to, from);
            Join(from, to);
            if (y == z) continue;
            // An outline ends where such a part begins.
            int side = Side(b, c, a), end = _nodes.Count;
            _nodes.Add(new() { Next = -1, Previous = -1, Crossing = -1, IsFound = true, Spot = Corner(a) });
            if (y > 0) Join(end, side); else Join(side, end);
        }
    }

    private int Side(int a, int b, int third)
    {
        var key = a < b ? (a, b) : (b, a);
        if (_sides.TryGetValue(key, out var side)) return side;
        int x = _colours[a], y = _colours[b];
        if (x == 0 || x < 0 && y > 0) (a, b) = (b, a);
        _nodes.Add(new() { Above = a, Below = b, Third = third, Next = -1, Previous = -1, Crossing = -1, IsBorder = x == 0 || y == 0 });
        return _sides[key] = _nodes.Count - 1;
    }

    private void Join(int from, int to)
    {
        var nodes = CollectionsMarshal.AsSpan(_nodes);
        nodes[from].Next = to; nodes[to].Previous = from;
    }

    /// <summary>A corner on the surface. On the boundary the triangles have it on the edge of the model, which may be beside the surface.</summary>
    private Spot Corner(int i) => On(_mesh.Parameters[2 * i], _mesh.Parameters[2 * i + 1]);

    /// <summary>Finds every place where the colours change along the boundary.</summary>
    private void Cross()
    {
        var number = 0; var nodes = CollectionsMarshal.AsSpan(_nodes); var p = _mesh.Parameters; _loose.Clear(); _edges.Clear();
        foreach (var loop in _face.Loops)
        {
            var start = _mesh.Trims[number];
            for (var t = 0; t < loop.Length; t++, number++)
            {
                int first = _mesh.Trims[number], sides = _mesh.Trims[number + 1] - first;
                _trim.Bind(loop[t].Curve); _edges.Add(loop[t].Edge);
                for (var i = 0; i < sides; i++)
                {
                    int a = first + i, b = i == sides - 1 && t == loop.Length - 1 ? start : a + 1;
                    if (_colours[a] == _colours[b]) continue;
                    double from = _mesh.OnTrim[a], to = i == sides - 1 ? _trim.End : _mesh.OnTrim[a + 1], at;
                    var isNode = _sides.TryGetValue(a < b ? (a, b) : (b, a), out var side);
                    // Seen from within the face: from the side towards the third corner, and not along the side, where the value changes.
                    var inside = isNode ? nodes[side].Third : a;
                    double du = p[2 * b] - p[2 * a], dv = p[2 * b + 1] - p[2 * a + 1], inU = p[2 * inside] - p[2 * a], inV = p[2 * inside + 1] - p[2 * a + 1];
                    var along = du == 0 && dv == 0 ? 0 : (inU * du + inV * dv) / (du * du + dv * dv);
                    _alongU = inU - along * du; _alongV = inV - along * dv; _isBorder = _colours[a] == 0 || _colours[b] == 0;
                    // And from within the side: the end may be a pole.
                    double first1 = from + Hair * (to - from), last = to - Hair * (to - from);
                    at = _colours[a] > 0 || _colours[b] == 0 ? Root(_alongTrim, first1, last, _enough) : Root(_alongTrim, last, first1, _enough);
                    if (at == first1) at = from; else if (at == last) at = to;
                    _trim.At(at, 0); var spot = On(_trim.P.X, _trim.P.Y);
                    if (isNode) EndAt(ref nodes[side], Crossings.Count, spot); else _loose.Add(Crossings.Count);
                    Crossings.Add(new(number, i, _colours[b], spot));
                }
            }
        }
        // Where the sides of a very thin face cross, the triangles have them in parts. The curve that ends beside such a crossing ends in it.
        foreach (var c in _loose)
        {
            var spot = Crossings[c].Spot; var near = double.MaxValue; var end = -1;
            for (var i = 0; i < nodes.Length; i++)
            {
                if (nodes[i].IsFound || nodes[i].Next >= 0 && nodes[i].Previous >= 0) continue;
                Vec above = Corner(nodes[i].Above).Point, below = Corner(nodes[i].Below).Point; var off = (above - spot.Point).Length + (below - spot.Point).Length - (above - below).Length;
                if (off < near) { near = off; end = i; }
            }
            if (end >= 0) EndAt(ref nodes[end], c, spot);
        }

        static void EndAt(ref Node node, int crossing, in Spot spot) { node.IsFound = true; node.Spot = spot; node.Crossing = crossing; }
    }

    /// <summary>At a seam a surface meets itself, and a pole is one place for every direction. A curve that ends there goes on from there, when it does
    /// so without a corner.</summary>
    private void GoOn(Span<Node> nodes)
    {
        for (var i = 0; i < nodes.Length; i++)
        {
            if (nodes[i].Next >= 0 || nodes[i].Crossing < 0) continue;
            Spot end = nodes[i].Spot; var edge = _edges[Crossings[nodes[i].Crossing].Trim]; var way = Way(nodes[nodes[i].Previous].Spot, end, true);
            for (var j = 0; j < nodes.Length; j++)
            {
                if (nodes[j].Previous >= 0 || nodes[j].Crossing < 0 || _edges[Crossings[nodes[j].Crossing].Trim] != edge || (nodes[j].Spot.Point - end.Point).Length > _tolerance) continue;
                var on = Way(nodes[j].Spot, nodes[nodes[j].Next].Spot, false); if (!(Vec.Dot(way, on) > CurveFitter.Smooth * way.Length * on.Length)) continue;
                nodes[j].Spot = nodes[j].Spot with { Point = end.Point }; Join(i, j); break;
            }

            Vec Way(in Spot a, in Spot b, bool atEnd)
            {
                // At a pole the direction is not known well. An arc leaves its chord by the same angle at both ends.
                var isPole = edge < 0; var direction = ((ITracedCurve)this).Direction(a, b, false, atEnd ^ isPole); var chord = b.Point - a.Point;
                return isPole ? chord * (2 * Vec.Dot(chord, direction) / Vec.Dot(chord, chord)) - direction : direction;
            }
        }
    }

    /// <summary>The edges of a model are never quite on its surfaces, and they decide where a cut crosses them and on which side a corner is. So
    /// the surface may not be in the plane there. The cut is then a little beside it, straight down the surface, or along its end where that is
    /// in the way. Where the surface hardly leaves the plane that would be far, and the place stays as it is.</summary>
    private Spot ToPlane(in Spot spot)
    {
        At(spot.U, spot.V, 1); double value = Value(), sign = Math.Sign(value); if (sign * value <= _enough) return spot;
        Vec su = _surface.Du, sv = _surface.Dv; double inU = Vec.Dot(su, _direction), inV = Vec.Dot(sv, _direction), uu = Vec.Dot(su, su), uv = Vec.Dot(su, sv), vv = Vec.Dot(sv, sv);
        // As far as it is high, and up to 64 times that.
        double du = uv * inV - vv * inU, dv = uv * inU - uu * inV, part = value / (su * du + sv * dv).Length;
        if (!double.IsFinite(part)) return spot;
        Path(spot.U, spot.V, spot.U + part * du, spot.V + part * dv, sign);
        for (var to = 1; to <= 64; to *= 2)
            if (_along(to) <= 0) { var at = Root(_along, 0, to, _enough); return On(spot.U + at * _alongU, spot.V + at * _alongV); }
        return spot;
    }

    /// <summary>The place on a side between two triangles.</summary>
    private void Find(ref Node node)
    {
        double u = _mesh.Parameters[2 * node.Above], v = _mesh.Parameters[2 * node.Above + 1];
        Path(u, v, _mesh.Parameters[2 * node.Below], _mesh.Parameters[2 * node.Below + 1], 1);
        _isBorder = node.IsBorder;
        double start = Hair, end = 1 - Hair, at = Root(_along, start, end, _enough);
        node.Spot = at == start ? Corner(node.Above) : at == end ? Corner(node.Below) : On(u + at * _alongU, v + at * _alongV);
    }

    /// <summary>Goes from node to node, and makes a curve of them.</summary>
    private void Follow(int start)
    {
        var nodes = CollectionsMarshal.AsSpan(_nodes); int node = start, last = start;
        _places.Clear(); _creases.Clear();
        do
        {
            last = node; node = nodes[node].Next;
            nodes[last].IsDone = true; AddPlace(nodes[last].Spot, node < 0);
        } while (node >= 0 && node != start);
        int from = nodes[start].Crossing, to = nodes[last].Crossing;
        if (node == start) { from = to = -1; AddPlace(nodes[start].Spot, true); }
        _isBorder = nodes[start].IsBorder; var curves = Curves(node == start);
        if (curves.Length > 0 || from >= 0) Found.Add(new(curves, from, to));
    }

    /// <summary>The curves through the places.</summary>
    private CurveData[] Curves(bool isClosed)
    {
        AddKnots(_face.Surface.KnotsU, _face.Surface.DegreeU, true); AddKnots(_face.Surface.KnotsV, _face.Surface.DegreeV, false);
        return _fitter.Fit(_places, _creases, isClosed);
    }

    private bool IsSame(in Spot a, in Spot b) => (a.Point - b.Point).Length <= .01 * _tolerance;
    private bool TurnsBack(int i) => Vec.Dot(_places[i].Point - _places[i - 1].Point, _places[i + 1].Point - _places[i].Point) < 0;
    private bool IsBehind(in Spot a, in Spot b) => Ahead(a, b, false) < 0 && Ahead(a, b, true) < 0;
    /// <summary>Below zero when the curve runs against the way from one place to another, at the start or the end of that.</summary>
    private double Ahead(in Spot a, in Spot b, bool atEnd) => Vec.Dot(((ITracedCurve)this).Direction(a, b, false, atEnd), b.Point - a.Point);

    /// <summary>Several sides may meet the curve in one place. That is a corner of the triangles, which is needed once, or a pole, where the
    /// curve comes in at one parameter and goes on at another.</summary>
    /// <param name="isEnd">The curve ends exactly there, so this place counts and not one just beside it.</param>
    private void AddPlace(Spot place, bool isEnd)
    {
        var point = place.Point;
        if (_places.Count > 0 && !IsNew(ref place, _places[^1]))
        {
            if (!isEnd || _places.Count == 1) return;
            _places.RemoveAt(_places.Count - 1); _creases.RemoveAt(_creases.Count - 1); AddPlace(place, true); return;
        }
        if (isEnd && place.Point != point)
        {
            for (int i = _places.Count - 1; i > 0 && _places[i].Point == place.Point; i--) _places[i] = _places[i] with { Point = point };
            place = place with { Point = point };
        }
        // Of three at a pole, the one in the middle says nothing.
        if (_places.Count > 1 && _places[^1].Point == place.Point && _places[^2].Point == place.Point) { _places[^1] = place; return; }
        _places.Add(place); _creases.Add(false);
    }

    /// <summary>Whether a place is another one than its neighbour. At a pole it is one in its parameters only, and gets the same point.</summary>
    private bool IsNew(ref Spot place, in Spot neighbour)
    {
        if (!IsSame(place, neighbour)) return true;
        if (Math.Abs(place.U - neighbour.U) <= 1e-3 * (_surface.U1 - _surface.U0) && Math.Abs(place.V - neighbour.V) <= 1e-3 * (_surface.V1 - _surface.V0)) return false;
        place = place with { Point = neighbour.Point };
        return true;
    }

    /// <summary>A surface may bend differently on both sides of a knot, which puts a corner into the curve. So it gets a place on each knot that it
    /// crosses.</summary>
    private void AddKnots(double[] knots, int degree, bool isU)
    {
        var near = 1e-9 * (knots[^1] - knots[0]);
        for (var k = degree; k < knots.Length - degree; k++)
        {
            // Cubic parts that share a knot only once bend alike there.
            if (knots[k] == knots[k - 1] || degree == 3 && knots[k] != knots[k + 1]) continue;
            for (var i = _places.Count - 2; i >= 0; i--)
            {
                Spot a = _places[i], b = _places[i + 1]; double from = (isU ? a.U : a.V) - knots[k], to = (isU ? b.U : b.V) - knots[k];
                if (a.Point == b.Point || Math.Min(from, to) > near || Math.Max(from, to) < -near) continue;
                if (Math.Abs(from) <= near && Math.Abs(to) <= near) { _creases[i] = true; continue; }
                // Where the normal jumps, the curve comes to the knot in one place and goes on from another, and follows the crease in between.
                Spot first = Math.Abs(from) <= near ? a : OnKnot(a, b, from / (from - to), _creases[i], isU, knots[k] + Math.Sign(from) * near);
                Spot last = Math.Abs(to) <= near ? b : OnKnot(a, b, from / (from - to), _creases[i], isU, knots[k] + Math.Sign(to) * near);
                int at = i; bool isCrease = _creases[i], isOne = IsSame(first, last);
                if (IsNew(ref first, a) && IsNew(ref first, b)) { _places.Insert(++at, first); _creases.Insert(at, isCrease); }
                if (isOne) continue;
                _creases[at] = true;
                if (IsNew(ref last, b)) { _places.Insert(at + 1, last); _creases.Insert(at + 1, isCrease); }
            }
        }
    }

    /// <summary>Where the curve between two places comes to a knot, seen from a hair beside it.</summary>
    private Spot OnKnot(in Spot a, in Spot b, double part, bool isCrease, bool isU, double knot)
    {
        double du = b.U - a.U, dv = b.V - a.V, u = isU ? knot : a.U + part * du, v = isU ? a.V + part * dv : knot; At(u, v, 1);
        if (isCrease) return new(u, v, _surface.P);
        // Along the knot, and no further than the two places are apart.
        var reach = (b.Point - a.Point).Length; double alongU = isU ? 0 : -Math.Sign(dv) * reach / _surface.Du.Length, alongV = isU ? Math.Sign(du) * reach / _surface.Dv.Length : 0;
        return Reach(u, v, Value(), alongU, alongV, 1e-4, out var found) ? found : part < .5 ? a : b;
    }

    // ---- The value on the surface --------------------------------------------------------------------------------------------------------

    private void At(double u, double v, int order) => _surface.At(Math.Clamp(u, _surface.U0, _surface.U1), Math.Clamp(v, _surface.V0, _surface.V1), order);
    private Spot On(double u, double v) { At(u, v, 0); return new(Math.Clamp(u, _surface.U0, _surface.U1), Math.Clamp(v, _surface.V0, _surface.V1), _surface.P); }

    private double Value(double u, double v) { At(u, v, _isPlane ? 0 : 1); return Value(); }
    private double Value() => _isPlane ? Vec.Dot(_surface.P - _origin, _direction) : _isBorder ? Math.Abs(Cosine()) - EdgeOn : Cosine();

    private double Cosine() { var n = Vec.Cross(_surface.Du, _surface.Dv); var length = n.Length; return length > 0 ? Vec.Dot(n, _direction) / length : 0; }

    private void Path(double fromU, double fromV, double toU, double toV, double sign) =>
        (_fromU, _fromV, _alongU, _alongV, _sign) = (fromU, fromV, toU - fromU, toV - fromV, sign);

    bool ITracedCurve.Between(in Spot a, in Spot b, bool isCrease, out Spot middle)
    {
        // Where another curve comes close, the middle can lie between the two. Other parts of the way find them nearer to the ends.
        foreach (var part in (ReadOnlySpan<double>)[.5, .3, .7, .1, .9]) if (Between(a, b, part, isCrease, out middle)) return true;
        middle = default; return false;
    }

    /// <summary>Finds the curve beside a place on the straight way between two others.</summary>
    private bool Between(in Spot a, in Spot b, double part, bool isCrease, out Spot found)
    {
        double du = b.U - a.U, dv = b.V - a.V, u = a.U + part * du, v = a.V + part * dv; At(u, v, 1); found = new(u, v, _surface.P);
        if (isCrease) return true;
        // At a right angle to the way, and no further than it is long.
        double e = Vec.Dot(_surface.Du, _surface.Du), f = Vec.Dot(_surface.Du, _surface.Dv), g = Vec.Dot(_surface.Dv, _surface.Dv), size = Math.Sqrt(e * g - f * f);
        return Reach(u, v, Value(), -(f * du + g * dv) / size, (e * du + f * dv) / size, .1 * Math.Min(part, 1 - part), out found);
    }

    /// <summary>Finds the curve from a place beside it.</summary>
    /// <param name="alongU">With alongV the way to go, no further than this, and back where the value is below zero. It leads to the left of the
    /// curve.</param>
    /// <param name="step">The first step, as a part of the way.</param>
    private bool Reach(double u, double v, double value, double alongU, double alongV, double step, out Spot found)
    {
        double sign = Math.Sign(value), at = 0; value *= sign; found = default;
        if (value > _enough && !double.IsFinite(alongU + alongV)) return false;
        Path(u, v, u + sign * alongU, v + sign * alongV, sign);
        // A long and narrow face bends within a small part of the way. The first step stays before that.
        var s = _face.Surface;
        double spansU = (s.CountU - s.DegreeU) * Math.Abs(alongU) / (_surface.U1 - _surface.U0), spansV = (s.CountV - s.DegreeV) * Math.Abs(alongV) / (_surface.V1 - _surface.V0);
        step = Math.Min(step, .1 / Math.Max(spansU, spansV)); var least = Hair * step;
        double room = Math.Min(Room(u, _alongU, _surface.U0, _surface.U1), Room(v, _alongV, _surface.V0, _surface.V1)), most = Math.Min(1, room);
        for (var round = 0; value > _enough; round++)
        {
            step = Math.Clamp(at + step, 0, most) - at;
            // The curve may leave the surface for a stretch that no corner notices. It goes along the end of the surface there, where the value
            // is about to reach zero.
            if (step == 0 && at == room && _along(at - .01) > 1.04 * value) break;
            if (round == 40 || Math.Abs(step) < least) return false;
            var next = _along(at + step);
            if (next <= 0) { at = Root(_along, at, at + step, _enough); break; }
            // On to where a parabola would touch zero. That is past a simple zero, and right at a double one, where two curves cross.
            if (next < value) { at += step; step *= Math.Min(2, 1 / (Math.Sqrt(value / next) - 1)); value = next; } else step *= at == 0 ? .5 : -.5;
        }
        found = at == 0 ? On(u, v) : On(u + at * _alongU, v + at * _alongV);
        return true;

        static double Room(double from, double along, double low, double high) => along == 0 ? double.PositiveInfinity : Math.Max(0, ((along > 0 ? high : low) - from) / along);
    }

    Vec ITracedCurve.Direction(in Spot a, in Spot b, bool isCrease, bool atEnd)
    {
        double du = b.U - a.U, dv = b.V - a.V, part = atEnd ? 1 - Hair : Hair, inU, inV;
        At(a.U + part * du, a.V + part * dv, _isPlane ? 1 : 2);
        Vec su = _surface.Du, sv = _surface.Dv;
        if (isCrease) return su * du + sv * dv;
        if (_isPlane) { inU = Vec.Dot(su, _direction); inV = Vec.Dot(sv, _direction); }
        else
        {
            inU = Vec.Dot(Vec.Cross(_surface.Duu, sv) + Vec.Cross(su, _surface.Duv), _direction);
            inV = Vec.Dot(Vec.Cross(_surface.Duv, sv) + Vec.Cross(su, _surface.Dvv), _direction);
            if (_isBorder && Vec.Dot(Vec.Cross(su, sv), _direction) < 0) { inU = -inU; inV = -inV; }
        }
        // The value rises to the right of the curve. Where that leads out of the surface, the curve goes along its end.
        var spot = atEnd ? b : a; var way = atEnd ? -1 : 1;
        if (IsOut(spot.U, -way * inV, _surface.U0, _surface.U1)) inV = 0;
        if (IsOut(spot.V, way * inU, _surface.V0, _surface.V1)) inU = 0;
        return sv * inU - su * inV;

        static bool IsOut(double at, double along, double low, double high) => (along > 0 ? high - at : at - low) < 1e-9 * (high - low);
    }

    /// <summary>Where a value that is above zero at a comes down to zero on the way to b. At a jump, the place just behind it.</summary>
    internal static double Root(Func<double, double> value, double a, double b, double enough)
    {
        double atA = value(a), atB = value(b), from = a, to = b;
        // An end that is zero, or so close to it that it was given to one side and is on the other, is the place only when the value does not
        // change further in.
        foreach (var near in (ReadOnlySpan<double>)[.5, .1, .01])
        {
            if (!(atA > enough) && from + near * (to - from) is var x && value(x) is var atX && atX > enough) { a = x; atA = atX; }
            if (!(atB < -enough) && to + near * (from - to) is var y && value(y) is var atY && atY < -enough) { b = y; atB = atY; }
        }
        if (!(atA > enough)) return from;
        if (!(atB < -enough)) return to;
        double least = 1e-13 * Math.Abs(b - a) + 1e-15 * (Math.Abs(a) + Math.Abs(b)), part = atA / (atA - atB);
        // Chandrupatla's method: a curve through the last three places where that is safe, else halves.
        for (var round = 0; round < 100 && Math.Abs(atA) > enough; round++)
        {
            double x = a + part * (b - a), atX = value(x), c, atC;
            if (atX > 0 == atA > 0) { c = a; atC = atA; } else { c = b; atC = atB; b = a; atB = atA; }
            a = x; atA = atX;
            if (Math.Abs(b - a) <= 2 * least) return atA > 0 ? b : a;
            double xi = (a - b) / (c - b), phi = (atA - atB) / (atC - atB);
            part = phi * phi < xi && (1 - phi) * (1 - phi) < 1 - xi
                ? atA / (atB - atA) * atC / (atB - atC) + (c - a) / (b - a) * atA / (atC - atA) * atB / (atC - atB) : .5;
            part = Math.Clamp(part, least / Math.Abs(b - a), 1 - least / Math.Abs(b - a));
        }
        return a;
    }
}
