using System.Runtime.InteropServices;
using M2DPlus.Core.Experimental.SurfaceMeshing;
using M2DPlus.Core.Experimental.SurfaceTracing;
using Triangle = M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer.Triangle;
using Vertex = M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer.Vertex;

namespace M2DPlus.Core.Experimental.IntervalVisibility;

// Where the plane cuts. All is decided at the corners that triangles share: each of them is above the plane or not, and a side with one of both
// has one place where it meets the plane. So loops close without looking for ends that are near each other, and what stays ends at the cut.
// Corners decide how the lines run, and the curves and surfaces where: each place is on the edge or the round face itself.
public sealed partial class ShapeInView
{
    /// <summary>A place on the cut.</summary>
    /// <param name="Next">How far it is from the corner that is alone on its side to the next one, and <paramref name="Last"/> to the last one.</param>
    /// <param name="Off">How far it is from there on the surface: the edge of a face may lie a little beside it.</param>
    private readonly record struct Place(Vec At, double Next, double Last, Vec Off);

    /// <summary>A place on the surface of a round face.</summary>
    /// <param name="IsPlain">It lies within a triangle, close to the straight way through that. The curve is found without it.</param>
    private readonly record struct OnFace(double U, double V, bool IsPlain);
    /// <summary>The way of a side of the cut through its face. The crop may shorten the side, and never its way.</summary>
    private readonly record struct Passage(int Face, OnFace From, OnFace To);

    // All of this only while the object is cut.
    /// <summary>For each part of the object how far a corner may lie above the plane and still count as in it.</summary>
    private double[] _limit = [];
    /// <summary>For each corner of each triangle whether it is above the plane.</summary>
    private bool[] _above = [];
    /// <summary>The sides on a bent edge that meet the plane, with the stretch of the edge.</summary>
    private readonly Dictionary<int, (ShapeEdge Edge, int Stretch)> _bent = [];
    /// <summary>Where a side meets the plane, and how far along it. Of two triangles the lower side has it.</summary>
    private readonly Dictionary<int, (Vec At, double Along)> _met = [];
    /// <summary>For each triangle the way of the cut through it, from the side that runs down to the one that runs up.</summary>
    private readonly Dictionary<int, Place[]> _lines = [];
    private readonly List<Passage> _passages = [];
    private CurveEvaluator? _curve;
    private SurfaceEvaluator? _surface;

    private bool IsCut(int side) => _above[side] != _above[ObjectShape.Next(side)];
    /// <summary>Whether all of this part is above the plane, but for what lies in it.</summary>
    private bool OnlyStands(int face) => _limit.Length > 0 && face >= 0 && double.IsNegativeInfinity(_limit[Shape.PartOf[face]]);
    private bool IsInner(int side) => Shape.Twins[side] is >= 0 and var twin && Shape.FaceOf[twin / 3] == Shape.FaceOf[side / 3];
    private int Lower(int side) => Shape.Twins[side] is >= 0 and var twin ? Math.Min(side, twin) : side;
    private Vec Corner(int c) { var i = 3 * Shape.Corners[c]; return new(_q[i], _q[i + 1], _q[i + 2]); }
    private Vec InView(Vec p) => new(_to.Xx * p.X + _to.Xy * p.Y + _to.Xz * p.Z + _to.X, _to.Yx * p.X + _to.Yy * p.Y + _to.Yz * p.Z + _to.Y, _to.Zx * p.X + _to.Zy * p.Y + _to.Zz * p.Z + _to.Z);

    /// <summary>
    /// Tells the corners above the plane from the others. What lies in the plane is not cut, as if the plane ran just above it. That goes for whole
    /// faces: a corner of a round or leaning face that happens to be near the plane is no reason to move the line there.
    /// Each part of an object is judged by itself. One that is not clearly on both sides of the plane is not cut: it stays, or only its foot does when
    /// it stands on the plane. A hollow is open from where it stands on up.
    /// </summary>
    private void Level()
    {
        const double Hair = 1e-4; var corners = Shape.Corners; double Height(int c) => _q[3 * corners[c] + 2] - _view.Cut;
        var parts = new (double Low, double High, double Limit, double Volume)[Shape.Solid.Length]; Array.Fill(parts, (double.MaxValue, double.MinValue, 0, 0)); var flat = new List<(int From, int To)>();
        for (int from = 0, to; from < Shape.Triangles; from = to)
        {
            var face = Shape.FaceOf[from]; to = Shape.IsMesh ? from + 1 : from + Shape.Faces[face].Count; // the face of a mesh need not be flat
            ref var part = ref parts[Shape.PartOf[face]]; double low = double.MaxValue, high = double.MinValue;
            for (var t = from; t < to; t++)
            {
                double a = Height(3 * t), b = Height(3 * t + 1), c = Height(3 * t + 2); part.Volume += Up(t) * (a + b + c);
                low = Math.Min(low, Math.Min(a, Math.Min(b, c))); high = Math.Max(high, Math.Max(a, Math.Max(b, c)));
            }
            part.Low = Math.Min(part.Low, low); part.High = Math.Max(part.High, high);
            if (low >= -_tolerance && high <= _tolerance && (!Shape.IsMesh || IsLevel(from))) { part.Limit = Math.Max(part.Limit, high); flat.Add((from, to)); }
        }
        _limit = [.. parts.Select((p, i) => !(p.High > _tolerance) ? double.PositiveInfinity : p.Low >= -_tolerance && !(Shape.Solid[i] && p.Volume < 0) ? double.NegativeInfinity : p.Limit + Hair * _tolerance)];
        _above = new bool[corners.Length]; for (var c = 0; c < corners.Length; c++) _above[c] = Height(c) > _limit[Shape.PartOf[Shape.FaceOf[c / 3]]];
        foreach (var (from, to) in flat) if (OnlyStands(Shape.FaceOf[from])) Array.Clear(_above, 3 * from, 3 * (to - from));
        foreach (var edge in Shape.Edges)
            if (edge.Curve is not null) for (var i = 0; i < edge.Sides.Length; i++) if (edge.Sides[i] is >= 0 and var h && IsCut(h)) _bent[Lower(h)] = (edge, i);

        bool IsLevel(int t) { var n = Vec.Cross(Corner(3 * t + 1) - Corner(3 * t), Corner(3 * t + 2) - Corner(3 * t)); return Math.Abs(n.Z) > .99995 * n.Length; }
    }

    /// <summary>Where a way passes the plane, if it starts on one side of it and ends in it or on the other.</summary>
    private bool Passes(Func<double, Vec> way, double end, out Vec at, out double along)
    {
        var enough = 1e-6 * _tolerance; along = end; at = way(end); double from = 0, to = end, high = at.Z - _view.Cut; if (Math.Abs(high) <= enough) return true;
        var low = way(0).Z - _view.Cut; if (low > 0 == high > 0) return false;
        for (int k = 0, last = 0; k < 60; k++)
        {
            along = from + (to - from) * low / (low - high); at = way(along); var z = at.Z - _view.Cut; if (Math.Abs(z) <= enough) break;
            // An end that stays twice counts for half, so that both come closer.
            if (z > 0 == high > 0) { (to, high) = (along, z); if (last > 0) low /= 2; last = 1; } else { (from, low) = (along, z); if (last < 0) high /= 2; last = -1; }
        }
        return true;
    }

    /// <summary>A way in a round face: straight in the parameters of its surface. Null where there is no surface to follow.</summary>
    /// <param name="corner">Where it starts. It goes to <paramref name="next"/> times the way to the corner after that and <paramref name="last"/> times
    /// the way to the one before.</param>
    /// <param name="off">It runs this far beside the surface.</param>
    private Func<double, Vec>? OnSurface(int corner, double next, double last, Vec off = default)
    {
        if (Shape.Faces[Shape.FaceOf[corner / 3]].Data is not { Surface: { } surface }) return null;
        var (u, v, anyU, anyV) = Parameters(corner, 0, 0); var (u1, v1, anyU1, anyV1) = Parameters(corner, next, last);
        if (anyU) u = u1; else if (anyU1) u1 = u; if (anyV) v = v1; else if (anyV1) v1 = v;
        double du = u1 - u, dv = v1 - v; var s = _surface!;
        return t => { s.Bind(surface); s.At(Math.Clamp(u + t * du, s.U0, s.U1), Math.Clamp(v + t * dv, s.V0, s.V1), 0); return InView(s.P) + off; };
    }

    /// <summary>The place at the end of such a way. Of the two parameters one can be anything at a pole, so a corner there takes that of the others.</summary>
    private (double U, double V, bool AnyU, bool AnyV) Parameters(int corner, double next, double last)
    {
        var face = Shape.Faces[Shape.FaceOf[corner / 3]]; if (face is not { Data: { } data, Mesh: { } mesh }) return default;
        var s = _surface ??= new(Effort.Uncounted()); double u = 0, v = 0, byU = 0, byV = 0, ownU = 0, ownV = 0;
        Add(corner, 1 - next - last); Add(ObjectShape.Next(corner), next); Add(ObjectShape.Next(ObjectShape.Next(corner)), last);
        return (byU == 0 ? ownU : u / byU, byV == 0 ? ownV : v / byV, byU == 0, byV == 0);
        void Add(int c, double part)
        {
            if (part == 0) return;
            var i = mesh.Triangles[c - 3 * face.First]; double atU = mesh.Parameters[2 * i], atV = mesh.Parameters[2 * i + 1]; var (anyU, anyV) = (false, false);
            if (mesh.AtPoles.Length > 0 && i < mesh.Trims[^1]) { s.Bind(data.Surface); s.At(atU, atV, 1); anyU = s.Du.Length * (s.U1 - s.U0) <= Same; anyV = s.Dv.Length * (s.V1 - s.V0) <= Same; }
            if (anyU) ownU = atU; else { u += part * atU; byU += part; }
            if (anyV) ownV = atV; else { v += part * atV; byV += part; }
        }
    }

    private (Vec At, double Along) Meets(int side)
    {
        var h = Lower(side); if (_met.TryGetValue(h, out var met)) return met;
        Vec a = Corner(h), b = Corner(ObjectShape.Next(h)); double low = a.Z - _view.Cut, high = b.Z - _view.Cut; Func<double, Vec>? way = null;
        if (_bent.TryGetValue(h, out var on))
        {
            var (edge, i) = on; var curve = _curve ??= new(Effort.Uncounted()); var back = edge.Chain[i] != Shape.Corners[h]; double from = edge.At[back ? i + 1 : i], to = edge.At[back ? i : i + 1];
            curve.Bind(edge.Curve!); way = t => { curve.At(from + t * (to - from), 0); return InView(curve.P); };
        }
        else if (IsInner(h)) way = OnSurface(h, 1, 0);
        // What lies in the plane counts as below it, and there the line meets the corner itself.
        if (Math.Min(low, high) >= 0) met = low < high ? (a, 0) : (b, 1);
        else if (way is null || !Passes(way, 1, out met.At, out met.Along)) { var t = low / (low - high); met = (a + (b - a) * t, t); }
        return _met[h] = met;
    }

    /// <summary>The way of the cut through a triangle.</summary>
    /// <param name="one">The corner that is alone on its side.</param>
    private Place[] Line(int one)
    {
        var line = new List<Place>(); var last = ObjectShape.Next(ObjectShape.Next(one)); var enough = _view.Mesh / 10;
        Place On(int side)
        {
            var (at, along) = Meets(side); if (Shape.Corners[Lower(side)] != Shape.Corners[side]) along = 1 - along;
            double next = side == one ? along : 0, last = side == one ? 0 : 1 - along; return new(at, next, last, OnSurface(one, next, last) is { } way ? at - way(1) : default);
        }
        Place from = On(_above[one] ? one : last), to = On(_above[one] ? last : one);
        line.Add(from); Between(from, to, 8); line.Add(to); return [.. line];

        // A place of the true line between two others, until the sides are close enough to it. It lies on the way from the lone corner through the
        // middle of the two to the side across. Within the face it may lie beyond: a surface bulges over the sides of its triangles.
        void Between(in Place a, in Place b, int deep)
        {
            double x = b.At.X - a.At.X, y = b.At.Y - a.At.Y, length = Math.Sqrt(x * x + y * y), next = (a.Next + b.Next) / 2, last = (a.Last + b.Last) / 2, across = 1 / (next + last); var off = (a.Off + b.Off) * .5;
            if (deep == 0 || !(length > enough) || OnSurface(one, next, last, off) is not { } way || !Passes(way, across, out var at, out var t) && !(IsInner(ObjectShape.Next(one)) && Passes(way, 2 * across, out at, out t))) return;
            double dx = at.X - a.At.X, dy = at.Y - a.At.Y, along = dx * x + dy * y, beside = Math.Abs(dx * y - dy * x) / length;
            if (!(along > 0 && along < length * length && beside > enough && beside < length)) return;
            var middle = new Place(at, t * next, t * last, off); Between(a, middle, deep - 1); line.Add(middle); Between(middle, b, deep - 1);
        }
    }

    /// <summary>Follows the plane from triangle to triangle. Until the crop is done, each side of a loop has the number of its passage instead of its
    /// face.</summary>
    private void Cut()
    {
        var loops = new List<CutLoop>(); var points = new List<double>(); var sides = new List<int>();
        var ends = new List<int>(); for (var h = 0; h < Shape.Twins.Length; h++) if (Shape.Twins[h] < 0) ends.Add(h);
        int Part(int side) => Shape.PartOf[Shape.FaceOf[side / 3]];
        // Where the cut goes on beyond a side. A sheet ends there. In a solid only triangles without any width can be missing: it goes on at the nearest
        // side where it has not been, best at one that runs down. Only a sliver that is folded over runs the other way.
        int Across(int side, int start)
        {
            var next = Shape.Twins[side]; if (next >= 0 || !Shape.Solid[Part(side)]) return next;
            var at = Meets(side).At; var least = (Up: true, Far: double.MaxValue);
            foreach (var e in ends)
                if (Part(e) == Part(side) && IsCut(e) && (e == start || !_lines.ContainsKey(e / 3)) && (!_above[e], (Meets(e).At - at).Length) is var found && found.CompareTo(least) < 0) { least = found; next = e; }
            return next;
        }
        // Within one face the cut goes straight on from triangle to triangle, unless the face is bent. The corners of a flat one may lie a little
        // beside it, which is no bend. It can lead far away where the plane hardly leans from the face, and then the line stays on the triangles.
        bool GoesOn(in Passage way, double x, double y)
        {
            if (sides.Count == 0 || _passages[sides[^1]] is var last && (last.Face != way.Face || IsSeam(last.To, way))) return false; var near = Shape.Faces[way.Face].Round || Shape.IsMesh ? Same : _tolerance;
            double ux = points[^2] - points[^4], uy = points[^1] - points[^3], wx = x - points[^4], wy = y - points[^3], part = Math.Clamp((ux * wx + uy * wy) / (wx * wx + wy * wy), 0, 1), dx = ux - part * wx, dy = uy - part * wy;
            return dx * dx + dy * dy <= near * near; // how far the corner between the two would be from one side
        }
        // A place where a surface meets itself stays: its curve needs both ends of the surface.
        bool IsSeam(OnFace end, in Passage way) => Shape.Faces[way.Face].Data is { Surface: var s } && (Math.Abs(end.U - way.From.U) > 1e-9 * (s.KnotsU[^1] - s.KnotsU[0]) || Math.Abs(end.V - way.From.V) > 1e-9 * (s.KnotsV[^1] - s.KnotsV[0]));
        void GoOn(OnFace to) => _passages[sides[^1]] = _passages[sides[^1]] with { To = to };
        void Put(Passage way, Vec p)
        {
            if (p.X == points[^2] && p.Y == points[^1]) return; // the next triangle starts where the last one ends, and at a seam elsewhere on the surface
            if (GoesOn(way, p.X, p.Y)) { points[^2] = p.X; points[^1] = p.Y; GoOn(way.To); }
            else if (Math.Abs(p.X - points[^2]) + Math.Abs(p.Y - points[^1]) > Same) { sides.Add(_passages.Count); _passages.Add(way); points.Add(p.X); points.Add(p.Y); }
        }
        void Follow(int enter)
        {
            points.Clear(); sides.Clear(); var right = 0; var start = enter; OnFace first = default;
            do
            {
                int t = enter / 3, next = ObjectShape.Next(enter), leave = IsCut(next) ? next : ObjectShape.Next(next), one = leave == next ? next : enter; var line = _lines[t] = Line(one);
                // Where the material lies on the left, the cut enters a triangle on the side that runs down.
                var down = _above[enter]; right += down ? 1 : -1; if (!down) line = [.. Enumerable.Reverse(line)];
                OnFace On(int i)
                {
                    var (u, v, _, _) = Parameters(one, line[i].Next, line[i].Last); Vec way = line[^1].At - line[0].At, at = line[i].At - line[0].At;
                    return new(u, v, i > 0 && i < line.Length - 1 && Math.Abs(way.X * at.Y - way.Y * at.X) < 2 * _view.Mesh * way.Length);
                }
                var from = On(0); if (points.Count == 0) { points.Add(line[0].At.X); points.Add(line[0].At.Y); first = from; }
                for (var i = 0; i < line.Length; i++) { var to = On(i); Put(new(Shape.FaceOf[t], from, to), line[i].At); from = to; }
                enter = Across(leave, start);
            }
            while (enter >= 0 && !_lines.ContainsKey(enter / 3));
            var closed = enter >= 0; if (closed)
            {
                Put(new(Shape.FaceOf[enter / 3], first, first), new(points[0], points[1], 0));
                // It may have begun in the middle of a flat face.
                if (sides.Count > 1 && _passages[sides[0]] is var begin && GoesOn(begin, points[2], points[3])) { points.RemoveRange(0, 2); sides.RemoveAt(0); GoOn(begin.To); }
                points.RemoveRange(points.Count - 2, 2); // the start again
            }
            if (sides.Count > (closed ? 2 : 0)) { var loop = new CutLoop([.. points], [.. sides], closed); loops.Add(right < 0 != _mirrored ? Reversed(loop) : loop); }
        }
        foreach (var h in ends) if (!Shape.Solid[Part(h)] && IsCut(h) && !_lines.ContainsKey(h / 3)) Follow(h);
        for (var h = 0; h < Shape.Twins.Length; h++) if (IsCut(h) && _above[h] && !_lines.ContainsKey(h / 3)) Follow(h);
        int PartOf(CutLoop l) => Shape.PartOf[_passages[l.Faces[0]].Face];
        int BodyOf(CutLoop l) => Shape.BodyOf[PartOf(l)];
        int Round(int side) => side >= 0 && _passages[side].Face is var face && Shape.Faces[face].Round ? face : -1;
        Regions = [.. CutRegion.Of(loops.FindAll(l => Shape.Solid[PartOf(l)]), BodyOf, Round, true, _view), .. CutRegion.Of(loops.FindAll(l => !Shape.Solid[PartOf(l)]), BodyOf, Round, false, _view)];
        for (var i = 0; i < Regions.Length; i++)
        {
            var (region, area) = Regions[i]; region = Array.ConvertAll(region, WithCurves);
            Regions[i] = new(region, area == 0 ? 0 : area + region.Sum(l => l.Runs.Sum(r => Beside(l, r))));
        }
    }

    /// <summary>A loop with its faces, and with the true curves through those that are round.</summary>
    private CutLoop WithCurves(CutLoop loop)
    {
        var (points, n) = (loop.Points, loop.Faces.Length); var sides = Array.ConvertAll(loop.Faces, i => i < 0 ? new(-1, default, default) : _passages[i]); var runs = new List<CutRun>();
        // No run goes on over the start, unless all is in one face.
        var start = loop.Closed && sides[^1].Face == sides[0].Face ? Array.FindIndex(sides, s => s.Face != sides[0].Face) : 0;
        if (start > 0) (points, sides) = ([.. points[(2 * start)..], .. points[..(2 * start)]], [.. sides[start..], .. sides[..start]]);
        for (int from = 0, to; from < n; from = to)
        {
            for (to = from + 1; to < n && sides[to].Face == sides[from].Face; to++) { }
            runs.Add(new(from, to, Curves(from, to)));
        }
        // The border of the crop goes on from where a curve meets it.
        for (var i = 0; i < runs.Count; i++) if (sides[runs[i].From].Face < 0) runs[i] = runs[i] with { Curves = Along(i) };
        return new(points, Array.ConvertAll(sides, s => s.Face), loop.Closed) { Runs = [.. runs] };

        CurveData[] Curves(int from, int to)
        {
            if (sides[from].Face < 0 || Shape.Faces[sides[from].Face] is not { Data: { } data, Mesh: { } mesh, Turned: var turned }) return [];
            var places = new List<(double U, double V)>();
            for (var i = from; i < to; i++)
            {
                var (_, a, b) = sides[i]; if (i == from || !a.IsPlain) places.Add((a.U, a.V)); if (i == to - 1 || !b.IsPlain) places.Add((b.U, b.V));
            }
            var tracer = _tools.Tracer; tracer.Bind(data, mesh, turned); var origin = Own(0, 0);
            return loop.Closed && to - from == n ? tracer.Cut(origin, _z, places, null, null) : tracer.Cut(origin, _z, places, End(from, from - 1), End(to, to));
        }
        // A curve ends at the corner between two faces, which both share, or where it meets the border of the crop.
        CutEnd End(int corner, int beyond)
        {
            var k = 2 * corner % points.Length; double x = points[k], y = points[k + 1]; Vec across = default; bool Is(double a, double b) => Math.Abs(a - b) <= Same;
            if (loop.Closed ? sides[(beyond + n) % n].Face < 0 : beyond < 0 || beyond == n) across = Is(x, _view.X0) || Is(x, _view.X1) ? _x : Is(y, _view.Y0) || Is(y, _view.Y1) ? _y : across;
            return new(Own(x, y), across);
        }
        CurveData[] Along(int run)
        {
            CurveData[] before = runs[(run + runs.Count - 1) % runs.Count].Curves, after = runs[(run + 1) % runs.Count].Curves; if (before.Length + after.Length == 0) return [];
            var corners = Enumerable.Range(runs[run].From, runs[run].To - runs[run].From + 1).Select(i => End(i, i).At).ToArray();
            if (before.Length > 0) corners[0] = new(before[^1].Points[^4], before[^1].Points[^3], before[^1].Points[^2]); if (after.Length > 0) corners[^1] = new(after[0].Points[0], after[0].Points[1], after[0].Points[2]);
            return [.. corners.Zip(corners.Skip(1)).Where(s => s.First != s.Second).Select(s => CurveFitter.Line(s.First, s.Second))];
        }
    }

    /// <summary>How much more the curves of a run enclose than its sides, seen from where the loop starts.</summary>
    private double Beside(CutLoop loop, in CutRun run)
    {
        if (run.Curves.Length == 0) return 0;
        var p = loop.Points; double sum = 0, x = p[0], y = p[1];
        for (var i = run.From; i < run.To; i++) { int a = 2 * i, b = 2 * (i + 1) % p.Length; sum -= (p[a] - x) * (p[b + 1] - y) - (p[b] - x) * (p[a + 1] - y); }
        foreach (var c in run.Curves)
        {
            var curve = _tools.Curve; curve.Bind(c);
            for (var s = c.Degree - 1; s < c.Count - 1; s++)
            {
                double from = c.Knots[s], half = (c.Knots[s + 1] - from) / 2; if (!(half > 0)) continue;
                foreach (var (at, weight) in Gauss)
                {
                    curve.At(from + half * (1 + at), 1, s); Vec q = InView(curve.P), way = InView(curve.P + curve.D) - q;
                    sum += weight * half * ((q.X - x) * way.Y - (q.Y - y) * way.X);
                }
            }
        }
        return sum / 2;
    }

    /// <summary>Gauss's five places between -1 and 1 and their weights.</summary>
    private static readonly (double At, double Weight)[] Gauss =
        [(0, .5688888888888889), (-.5384693101056831, .4786286704993665), (.5384693101056831, .4786286704993665), (-.906179845938664, .2369268850561891), (.906179845938664, .2369268850561891)];

    /// <summary>A place in the plane, as the object has it.</summary>
    private Vec Own(double x, double y) => (_x * (x - _to.X) + _y * (y - _to.Y) + _z * (_view.Cut - _to.Z)) * (1 / Math.Cbrt(Math.Abs(_to.Determinant)));

    private CutLoop Reversed(CutLoop l)
    {
        foreach (var side in l.Faces) { var (face, from, to) = _passages[side]; _passages[side] = new(face, to, from); }
        var points = new double[l.Points.Length]; for (var i = 0; i < points.Length; i += 2) { points[i] = l.Points[points.Length - 2 - i]; points[i + 1] = l.Points[points.Length - 1 - i]; }
        // The side that closes a loop stays the last.
        var open = l.Closed ? l.Faces.Length - 1 : l.Faces.Length; return new(points, [.. Enumerable.Reverse(l.Faces[..open]), .. l.Faces[open..]], l.Closed);
    }

    /// <summary>The triangles that can hide something: below the plane, not wholly beyond the far end, and not turned away on a closed object. Material
    /// that is cut gets a lid, because it hides what is under it. So that it also hides what lies in the plane it is a little higher.</summary>
    private void Hide(bool cut, PlaneMesh caps)
    {
        var list = new List<Triangle>(Shape.Triangles / 2 + 8); var v = _view; var t = _tolerance;
        Vertex At(int c) { var p = Corner(c); return new(p.X, p.Y, p.Z); }
        Vertex On(Vec p) => new(p.X, p.Y, v.Cut);
        for (var i = 0; i < Shape.Triangles; i++)
        {
            Vertex a = At(3 * i), b = At(3 * i + 1), c = At(3 * i + 2);
            if (Shape.Closed && !(Up(i) > 0) && !OnlyStands(Shape.FaceOf[i]) || Most(a.Z, b.Z, c.Z) < v.Far - t || Most(a.X, b.X, c.X) < v.X0 - t || Least(a.X, b.X, c.X) > v.X1 + t || Most(a.Y, b.Y, c.Y) < v.Y0 - t || Least(a.Y, b.Y, c.Y) > v.Y1 + t) continue;
            var face = Shape.FaceOf[i]; if (!cut || !_lines.TryGetValue(i, out var line)) { if (!cut || !_above[3 * i]) list.Add(new(a, b, c, face)); continue; }
            // What is below the line: around the lone corner, or from the next corner to the last and the line.
            var one = 3 * i; while (_above[one] == _above[ObjectShape.Next(one)] || _above[one] == _above[ObjectShape.Next(ObjectShape.Next(one))]) one++;
            var next = ObjectShape.Next(one); if (_above[one]) list.Add(new(At(next), At(ObjectShape.Next(next)), On(line[^1].At), face));
            for (var k = line.Length - 1; k > 0; k--) list.Add(new(At(_above[one] ? next : one), On(line[k].At), On(line[k - 1].At), face));
        }
        var points = new List<double>(); var loops = new List<int>();
        foreach (var region in Regions)
        {
            if (region.Area == 0) continue;
            points.Clear(); loops.Clear(); foreach (var l in region.Loops) { loops.Add(points.Count / 2); loops.Add(l.Points.Length / 2); points.AddRange(l.Points); }
            if (!caps.Build(CollectionsMarshal.AsSpan(points), CollectionsMarshal.AsSpan(loops))) continue;
            var lid = caps.Triangles(); Vertex P(int i) { var (x, y) = 2 * i < points.Count ? (points[2 * i], points[2 * i + 1]) : caps.Point(i); return new(x, y, v.Cut + 3 * t); }
            for (var i = 0; i < lid.Length; i += 3) list.Add(new(P(lid[i]), P(lid[i + 1]), P(lid[i + 2]), Shape.Faces.Length));
        }
        Triangles = [.. list];

        static double Most(double a, double b, double c) => Math.Max(a, Math.Max(b, c));
        static double Least(double a, double b, double c) => Math.Min(a, Math.Min(b, c));
    }
}
