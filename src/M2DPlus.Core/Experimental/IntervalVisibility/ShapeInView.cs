using System.Runtime.InteropServices;
using M2DPlus.Core.Experimental.SurfaceMeshing;
using M2DPlus.Core.Experimental.SurfaceTracing;
using Triangle = M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer.Triangle;
using Vertex = M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer.Vertex;

namespace M2DPlus.Core.Experimental.IntervalVisibility;

public enum StrokeRole : byte
{
    Edge,
    /// <summary>An edge with only one of its faces turned to the viewer, or a side of a mesh triangle like that.</summary>
    Outline,
    /// <summary>A round face turns away from the viewer.</summary>
    Fold,
    /// <summary>A curve of its own.</summary>
    Wire,
    /// <summary>An edge of a closed object with both faces turned away. It is never seen.</summary>
    Behind,
    /// <summary>An object that is only a point.</summary>
    Point,
    /// <summary>Where the far end of the view cuts the object.</summary>
    End
}

/// <summary>One line of an object that may be seen.</summary>
/// <param name="Points">x, y, z in the view.</param>
/// <param name="FaceA">The faces beside it, or -1.</param>
/// <param name="Edge">The edge it is a part of, or -1.</param>
/// <param name="Curve">The bent curve it is a part of, where the object has it. Null when it is no more than its points.</param>
/// <param name="At">With a curve, where each point lies on it.</param>
/// <param name="Near">Its nearest height.</param>
/// <param name="Length">In space.</param>
public sealed record Stroke(double[] Points, StrokeRole Role, int FaceA, int FaceB, int Edge, CurveData? Curve, double[]? At, double Near, double Length)
{
    /// <summary>A curve that belongs to an edge is counted there.</summary>
    internal long Bytes => 120 + 8L * (Points.Length + (At?.Length ?? 0) + (Edge < 0 && Curve is { } c ? c.Knots.Length + c.Points.Length : 0));
    private double Side(int i) { var p = Points; double x = p[i] - p[i - 3], y = p[i + 1] - p[i - 2], z = p[i + 2] - p[i - 1]; return Math.Sqrt(x * x + y * y + z * z); }

    /// <summary>The points between two fractions of its length.</summary>
    public double[] Part(double from, double to) => Part(from, to, null);

    /// <param name="at">Where they are on the curve, when there is one.</param>
    public double[] Part(double from, double to, out double[]? at) { var on = At is null ? null : new List<double>(); var points = Part(from, to, on); at = on?.ToArray(); return points; }

    private double[] Part(double from, double to, List<double>? on)
    {
        if (from <= 0 && to >= 1) { on?.AddRange(At!); return Points; }
        var p = Points; double a = from * Length, b = to * Length, done = 0; var q = new List<double>();
        for (var i = 3; i < p.Length && done < b; i += 3)
        {
            var l = Side(i); if (done + l > a) { if (q.Count == 0) Add((a - done) / l); Add((b - done) / l); }
            done += l;
            void Add(double t) { t = Math.Clamp(t, 0, 1); for (var k = 0; k < 3; k++) q.Add(p[i - 3 + k] + t * (p[i + k] - p[i - 3 + k])); on?.Add(On(i / 3, t)); }
        }
        return [.. q];
    }

    /// <summary>Where the curve passes a place between a point and the one before it. Its parameter need not run evenly there.</summary>
    private double On(int point, double part)
    {
        double from = At![point - 1], to = At[point]; if (part is 0 or 1) return part == 0 ? from : to;
        var curve = new CurveEvaluator(Effort.Uncounted()); curve.Bind(Curve!); Vec Place(double at) { curve.At(at, 0); return curve.P; }
        Vec start = Place(from), way = Place(to) - start; var square = Vec.Dot(way, way);
        return FaceTracer.Root(at => part * square - Vec.Dot(Place(at) - start, way), from, to, 1e-9 * square);
    }

    /// <summary>Whether a line never leaves one place in the drawing. Nobody would see it.</summary>
    public static bool IsPlace(ReadOnlySpan<double> points, double tolerance)
    {
        double x0 = points[0], x1 = x0, y0 = points[1], y1 = y0;
        for (var i = 3; i < points.Length; i += 3) { x0 = Math.Min(x0, points[i]); x1 = Math.Max(x1, points[i]); y0 = Math.Min(y0, points[i + 1]); y1 = Math.Max(y1, points[i + 1]); }
        return (x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0) <= tolerance * tolerance;
    }

    /// <summary>Whether a line runs straight from its start to its end in the drawing.</summary>
    /// <param name="within">This far beside it, or back, is nothing.</param>
    public static bool IsStraight(ReadOnlySpan<double> points, double within)
    {
        double x = points[^3] - points[0], y = points[^2] - points[1], length = Math.Sqrt(x * x + y * y), before = 0;
        for (var i = 3; i < points.Length; i += 3)
        {
            double dx = points[i] - points[0], dy = points[i + 1] - points[1], at = dx * x + dy * y;
            if (at < before - within * length || Math.Abs(dx * y - dy * x) > within * length) return false;
            before = Math.Max(before, at);
        }
        return length > 0;
    }

    /// <summary>The places on a curve at some parameters and three times between each two: points alone can leave out a bend.</summary>
    /// <param name="on">x, y, z in the view.</param>
    public static double[] Closer(double[] at, Func<double, (double X, double Y, double Z)> on)
    {
        var points = new double[12 * at.Length - 9];
        for (var i = 0; i < points.Length; i += 3) { var k = i / 12; var part = i / 3 % 4 / 4d; (points[i], points[i + 1], points[i + 2]) = on(part == 0 ? at[k] : at[k] + part * (at[k + 1] - at[k])); }
        return points;
    }

    /// <summary>The fractions between which it lies in a rectangle.</summary>
    internal void Within(in Extent b, List<(double From, double To)> found)
    {
        var p = Points; double at = 0; var first = found.Count;
        if (p.Length == 3 && p[0] >= b.X0 && p[0] <= b.X1 && p[1] >= b.Y0 && p[1] <= b.Y1) found.Add((0, 1));
        for (var i = 3; i < p.Length; i += 3)
        {
            double l = Side(i), x = p[i - 3], y = p[i - 2], dx = p[i] - x, dy = p[i + 1] - y, t0 = 0, t1 = 1;
            bool Inside(double value, double slope) { if (slope == 0) return value >= 0; var t = -value / slope; if (slope > 0) t0 = Math.Max(t0, t); else t1 = Math.Min(t1, t); return t0 < t1; }
            if (l > 0 && Inside(x - b.X0, dx) && Inside(b.X1 - x, -dx) && Inside(y - b.Y0, dy) && Inside(b.Y1 - y, -dy))
            {
                double from = (at + t0 * l) / Length, to = (at + t1 * l) / Length;
                if (found.Count > first && from <= found[^1].To + 1e-12) found[^1] = (found[^1].From, to); else found.Add((from, to));
            }
            at += l;
        }
    }
}

/// <summary>A rectangle in the drawing.</summary>
public readonly record struct Extent(double X0, double Y0, double X1, double Y1)
{
    public bool Meets(in Extent o) => X0 <= o.X1 && X1 >= o.X0 && Y0 <= o.Y1 && Y1 >= o.Y0;
    internal Extent With(in Extent o) => new(Math.Min(X0, o.X0), Math.Min(Y0, o.Y0), Math.Max(X1, o.X1), Math.Max(Y1, o.Y1));
    public Extent Grown(double by) => new(X0 - by, Y0 - by, X1 + by, Y1 + by);
}

/// <summary>One object in one view: where the plane cuts it, the triangles that can hide something, and the lines that may be seen. It depends
/// on nothing but the object and the view, so it is kept until one of them changes.</summary>
public sealed partial class ShapeInView
{
    public ObjectShape Shape { get; }
    /// <summary>Around all of the object, with what the view leaves out.</summary>
    public Extent Extent { get; }
    /// <summary>Where the plane cuts it, within the crop.</summary>
    public CutRegion[] Regions { get; private set; } = [];
    public Stroke[] Strokes { get; private set; } = [];
    /// <summary>Their faces are counted within the object. The lid on what is cut comes after the last.</summary>
    public Triangle[] Triangles { get; private set; } = [];
    /// <summary>Edges so short that the tolerance may swallow them.</summary>
    public int ShortEdges { get; }
    public long Bytes => 240 + 80L * Triangles.Length + Strokes.Sum(s => s.Bytes) + Regions.SelectMany(r => r.Loops).Sum(l => 80L + 8L * l.Points.Length + 4L * l.Faces.Length + l.Runs.Sum(r => 16L + r.Curves.Sum(Cost)));
    private static long Cost(CurveData c) => 80 + 8L * (c.Knots.Length + c.Points.Length);

    private readonly DrawnView _view;
    private readonly Tools _tools;
    private readonly double _tolerance;
    /// <summary>The axes of the view as the object has them, for directions.</summary>
    private readonly Vec _x, _y, _z;
    private readonly Affine _to;
    private readonly bool _mirrored, _clear;
    /// <summary>The corners in the view. Only while this is made.</summary>
    private double[] _q = [];
    private readonly List<Stroke> _strokes = [];
    /// <summary>The line that is made at the moment, and where its points lie on a curve.</summary>
    private readonly List<double> _run = [], _at = [];

    /// <summary>What one thread takes from object to object.</summary>
    internal sealed class Tools
    {
        internal readonly PlaneMesh Caps = new(); internal readonly FaceTracer Tracer; internal readonly CurveEvaluator Curve;
        internal Tools(DrawnView view, CancellationToken token) { var effort = new Effort(token); Tracer = new(IntervalPolicy.LineTolerance(view.Mesh), effort); Curve = new(effort); }
    }

    /// <summary>Null when the object does not reach into the view.</summary>
    internal static ShapeInView? Of(in PlacedShape placed, DrawnView view, Tools tools)
    {
        var shape = placed.Shape; if (placed.Whole) view = view.Uncut();
        if (shape.Points.Length == 0 || !view.Reaches(placed.Place, (shape.X0, shape.Y0, shape.Z0), (shape.X1, shape.Y1, shape.Z1), out var top)) return null;
        return new(shape, view.Turn.After(placed.Place), view, tools, top > view.Cut + view.Tolerance, placed.Clear);
    }

    private ShapeInView(ObjectShape shape, in Affine to, DrawnView view, Tools tools, bool cut, bool clear)
    {
        Shape = shape; _view = view; _tools = tools; _tolerance = view.Tolerance; _to = to; _clear = clear;
        var scale = Math.Cbrt(Math.Abs(to.Determinant)); _mirrored = to.Determinant < 0;
        _x = new Vec(to.Xx, to.Xy, to.Xz) * (1 / scale); _y = new Vec(to.Yx, to.Yy, to.Yz) * (1 / scale); _z = new Vec(to.Zx, to.Zy, to.Zz) * (1 / scale);
        var p = shape.Points; var q = _q = new double[p.Length]; double x0 = double.MaxValue, y0 = x0, x1 = double.MinValue, y1 = x1;
        for (var i = 0; i < p.Length; i += 3)
        {
            double x = p[i], y = p[i + 1], z = p[i + 2], u = to.Xx * x + to.Xy * y + to.Xz * z + to.X, v = to.Yx * x + to.Yy * y + to.Yz * z + to.Y;
            q[i] = u; q[i + 1] = v; q[i + 2] = to.Zx * x + to.Zy * y + to.Zz * z + to.Z; x0 = Math.Min(x0, u); x1 = Math.Max(x1, u); y0 = Math.Min(y0, v); y1 = Math.Max(y1, v);
        }
        Extent = new(x0, y0, x1, y1); ShortEdges = shape.Edges.Sum(Short);
        if (cut) { Level(); Cut(); }
        if (!view.CutOnly)
        {
            if (!clear) { Hide(cut, tools.Caps); EndTriangles(view.Far - _tolerance); }
            var folds = Folds();
            for (var e = 0; e < shape.Edges.Length; e++) Draw(shape.Edges[e], e);
            foreach (var fold in folds) { CurveFitter.End(fold.Curves, fold.From?.Place, fold.To?.Place); Draw(StrokeRole.Fold, fold.Face, fold.Curves); }
            if (shape.IsMesh || Array.Exists(shape.Faces, f => f is { Round: true, Data: null })) Turns();
            if (view.FarLines) End();
            if (q.Length == 3) _strokes.Add(new(q, StrokeRole.Point, -1, -1, -1, null, null, q[2], 0));
        }
        Strokes = [.. _strokes]; _strokes = []; _q = []; _changes = []; _flat = []; _limit = []; _above = []; _bent.Clear(); _met.Clear(); _lines.Clear(); _passages.Clear(); _curve = null; _surface = null;
    }

    /// <summary>1 for an edge up to twice the tolerance long. For a curve with corners the number of such sides.</summary>
    private int Short(ShapeEdge edge)
    {
        var most = 2 * _tolerance * (1 + 1e-9); var sides = edge.Curve is { Degree: 1 }; double length = 0; var count = 0;
        for (var i = 1; i < edge.Chain.Length; i++)
        {
            int a = 3 * edge.Chain[i - 1], b = 3 * edge.Chain[i]; double x = _q[b] - _q[a], y = _q[b + 1] - _q[a + 1], z = _q[b + 2] - _q[a + 2], side = Math.Sqrt(x * x + y * y + z * z);
            if (sides && side <= most) count++;
            length += side; if (!sides && length > most) return 0;
        }
        return sides ? count : 1;
    }

    /// <summary>Two places this near are one. A line through a corner passes several triangles there.</summary>
    private double Same => _view.Mesh / 1000;

    /// <summary>Takes away what lies beyond the far end: something that the plane leaves alone may be seen there.</summary>
    private void EndTriangles(double far)
    {
        static double Least(in Triangle t) => Math.Min(t.A.Z, Math.Min(t.B.Z, t.C.Z));
        if (!Array.Exists(Triangles, t => Least(t) < far)) return;
        var list = new List<Triangle>(Triangles.Length);
        foreach (var t in Triangles)
        {
            var (a, b, c) = (t.A, t.B, t.C); var under = (a.Z < far ? 1 : 0) + (b.Z < far ? 1 : 0) + (c.Z < far ? 1 : 0);
            if (under == 0) { list.Add(t); continue; }
            if (under == 3) continue;
            while (c.Z < far != (under == 1)) (a, b, c) = (b, c, a); // c is the one that is alone on its side
            Vertex x = On(b, c), y = On(c, a);
            if (under == 1) { list.Add(new(a, b, x, t.Face)); list.Add(new(a, x, y, t.Face)); } else list.Add(new(c, y, x, t.Face));
        }
        Triangles = [.. list];
        Vertex On(Vertex p, Vertex q) { var s = (far - p.Z) / (q.Z - p.Z); return new(p.X + s * (q.X - p.X), p.Y + s * (q.Y - p.Y), far); }
    }

    /// <summary>Above zero when a triangle is seen from its front, below when from its back.</summary>
    private double Up(int t)
    {
        int a = 3 * Shape.Corners[3 * t], b = 3 * Shape.Corners[3 * t + 1], c = 3 * Shape.Corners[3 * t + 2]; var q = _q;
        double ux = q[b] - q[a], uy = q[b + 1] - q[a + 1], vx = q[c] - q[a], vy = q[c + 1] - q[a + 1], n = ux * vy - uy * vx;
        // Edge-on within rounding is not seen.
        return Math.Abs(n) <= 1e-9 * (Math.Abs(ux) + Math.Abs(uy)) * (Math.Abs(vx) + Math.Abs(vy)) ? 0 : _mirrored ? -n : n;
    }

    /// <summary>From here on along an edge, one of its round faces shows the viewer another side.</summary>
    private sealed class Change { internal double At; internal Vec Place; internal int Side; }

    /// <param name="Curves">One after another, with a corner between each two.</param>
    /// <param name="From">Where it starts and ends at an edge. Null where it does not.</param>
    private readonly record struct Fold(int Face, CurveData[] Curves, Change? From, Change? To);

    /// <summary>For each edge two: those of the round face on its one side and on its other side. Null beside a flat one. The first change is the
    /// start of the edge.</summary>
    private Change[]?[] _changes = [];
    /// <summary>For each flat face 1 or -1, the side it shows the viewer, or 0 when it is seen edge-on.</summary>
    private int[] _flat = [];

    /// <summary>Where round faces turn away: as curves in them, and as changes along their edges. Both have the same places, so a line goes on along
    /// an edge exactly where it leaves a face.</summary>
    private List<Fold> Folds()
    {
        var folds = new List<Fold>(); _changes = new Change[2 * Shape.Edges.Length][]; _flat = new int[Shape.Faces.Length]; var (tracer, curve) = (_tools.Tracer, _tools.Curve);
        for (var f = 0; f < Shape.Faces.Length; f++)
        {
            var face = Shape.Faces[f];
            if (face is not { Data: { } data, Mesh: { } mesh, Turned: var turned })
            {
                // As a whole: of a narrow triangle rounding decides which way it looks.
                Vec n = default; for (var c = 3 * face.First; c < 3 * (face.First + face.Count); c += 3) n += Vec.Cross(Corner(c + 1) - Corner(c), Corner(c + 2) - Corner(c));
                var least = FaceTracer.EdgeOn * n.Length; _flat[f] = (n.Z > least ? 1 : n.Z < -least ? -1 : 0) * (_mirrored ? -1 : 1); continue;
            }
            tracer.Bind(data, mesh, turned); tracer.Outline(_z); var crossings = CollectionsMarshal.AsSpan(tracer.Crossings); var ends = new Change?[crossings.Length]; int t = 0, next = 0, sign = turned ? -1 : 1;
            foreach (var loop in data.Loops) foreach (var trim in loop)
            {
                int first = next, start = tracer.Colours[mesh.Trims[t]]; while (next < crossings.Length && crossings[next].Trim == t) next++;
                t++; if (trim.Edge < 0) continue;
                int e = 2 * trim.Edge; var edge = Shape.Edges[trim.Edge]; if (edge.FaceA != f || _changes[e] is not null) { e++; if (edge.FaceB != f || _changes[e] is not null) continue; }
                var changes = _changes[e] = new Change[next - first + 1]; changes[0] = new() { Side = sign * (trim.Reversed && next > first ? crossings[next - 1].After : start) };
                for (var i = 1; i < changes.Length; i++)
                {
                    // A trim against its edge has everything the other way round.
                    var c = trim.Reversed ? next - i : first + i - 1; var crossing = crossings[c]; var at = trim.Reversed ? edge.At.Length - 2 - crossing.Side : crossing.Side;
                    var change = changes[i] = ends[c] = new() { Side = sign * (!trim.Reversed ? crossing.After : c > first ? crossings[c - 1].After : start) };
                    if (edge.Curve is { } bent) { curve.Bind(bent); change.At = curve.Closest(crossing.Spot.Point, edge.At[at], edge.At[at + 1]); curve.At(change.At, 0); change.Place = curve.P; continue; }
                    Vec from = Own(edge.Chain[at]), along = Own(edge.Chain[at + 1]) - from; var part = Math.Clamp(Vec.Dot(crossing.Spot.Point - from, along) / Vec.Dot(along, along), 0, 1);
                    change.At = edge.At[at] + part * (edge.At[at + 1] - edge.At[at]); change.Place = from + along * part;
                }
            }
            foreach (var (curves, from, to) in tracer.Found) folds.Add(new(f, curves, from < 0 ? null : ends[from], to < 0 ? null : ends[to]));
        }
        // Two faces that run into each other turn away at one place, but for what their edge lies beside them. A closed edge ends where it starts,
        // and those are two places.
        for (var e = 0; e < _changes.Length; e += 2)
            if (_changes[e] is { Length: > 1 } a && _changes[e + 1] is { Length: > 1 } b)
                foreach (var change in b.AsSpan(1)) foreach (var other in a.AsSpan(1))
                    if ((other.Place - change.Place).Length <= _tolerance && Math.Abs(other.At - change.At) < (Shape.Edges[e / 2].At[^1] - Shape.Edges[e / 2].At[0]) / 2) { (change.At, change.Place) = (other.At, other.Place); break; }
        return folds;

        Vec Own(int corner) => new(Shape.Points[3 * corner], Shape.Points[3 * corner + 1], Shape.Points[3 * corner + 2]);
    }

    /// <param name="curves">In the face, one after another.</param>
    private void Draw(StrokeRole role, int face, CurveData[] curves)
    {
        foreach (var c in curves)
        {
            var curve = _tools.Curve; curve.Bind(c); Put(c.Knots[0]);
            for (var s = c.Degree - 1; s < c.Count - 1; s++)
            {
                double from = c.Knots[s], size = c.Knots[s + 1] - from; if (!(size > 0)) continue;
                // As many points as bring the lines between them within a fifth of the tolerance of the triangles.
                var n = 1; if (c.Degree > 1) foreach (var part in (ReadOnlySpan<double>)[0, .5, 1]) { curve.At(from + part * size, 2, s); n = Math.Max(n, (int)Math.Ceiling(size * Math.Sqrt(curve.DD.Length / (1.6 * _view.Mesh)))); }
                for (var k = 1; k <= n; k++) Put(k == n ? from + size : from + size * k / n);
            }
            Add(role, face, -1, -1, c.Degree > 1 ? c : null);

            void Put(double at) { curve.At(at, 0); this.Put(InView(curve.P), at); }
        }
    }

    private void Put(Vec p, double at) { _run.Add(p.X); _run.Add(p.Y); _run.Add(p.Z); _at.Add(at); }

    private void Draw(ShapeEdge edge, int number)
    {
        var (chain, sides, at) = (edge.Chain, edge.Sides, edge.At); var wire = edge.FaceA < 0; StrokeRole? role = null;
        void Flush()
        {
            if (role is null) return;
            if (edge.Curve is null) _run.RemoveRange(3, _run.Count - 6); // straight
            Add(role.Value, edge.FaceA, edge.FaceB, number, edge.Curve is { Degree: > 1 } bent ? bent : null);
        }
        Vec Point(int i) { var p = 3 * chain[i]; return new(_q[p], _q[p + 1], _q[p + 2]); }
        int Flat(int side) => Shape.IsMesh ? Math.Sign(Up(side / 3)) : _flat[Shape.FaceOf[side / 3]];
        var always = edge.Kind == EdgeKind.Sharp || edge.Kind == EdgeKind.Smooth && _view.Tangents || edge.Kind == EdgeKind.Seam && _view.Seams;
        // Of a part that stands on the plane only the edges in it are left, and those are seen. Of one that leaves the plane that is what runs along the
        // foot, which ends where the next face rises, however slowly.
        var stands = OnlyStands(edge.FaceA) || OnlyStands(edge.FaceB); var leaves = stands && Array.Exists(chain, c => _q[3 * c + 2] > _view.Cut + _tolerance);
        Change[]? a = _changes[2 * number], b = _changes[2 * number + 1]; int i = 0, j = 0;
        for (var k = 0; k + 1 < chain.Length; k++)
        {
            int h = sides.Length == 0 ? -1 : sides[k], g = h < 0 ? -1 : Shape.Twins[h], x = 0, y = 0; var known = g >= 0 && !stands;
            if (known) { if (Shape.FaceOf[h / 3] != edge.FaceA) (h, g) = (g, h); x = Flat(h); y = Flat(g); }
            if (leaves && !(h >= 0 && !_above[h] || g >= 0 && !_above[g])) { Flush(); role = null; continue; }
            var here = Point(k); double from = at[k], to;
            for (; from < at[k + 1]; from = to)
            {
                // Where one of its faces turns away the edge changes too.
                while (i + 1 < a?.Length && a[i + 1].At <= from) i++; while (j + 1 < b?.Length && b[j + 1].At <= from) j++;
                if (a is not null) x = a[i].Side; if (b is not null) y = b[j].Side;
                var next = i + 1 < a?.Length ? a[i + 1] : null; if (j + 1 < b?.Length && !(next?.At <= b[j + 1].At)) next = b[j + 1];
                (to, var there) = next?.At < at[k + 1] ? (next.At, InView(next.Place)) : (at[k + 1], Point(k + 1));
                var outline = stands ? g >= 0 && _above[h] != _above[g] : known && (Shape.Closed ? x > 0 != y > 0 : x * y <= 0); var behind = known && Shape.Closed && !_clear && !(x > 0) && !(y > 0);
                StrokeRole? now = behind ? always && _view.Hidden ? StrokeRole.Behind : null : outline ? StrokeRole.Outline : always ? wire ? StrokeRole.Wire : StrokeRole.Edge : null;
                if (now != role) { Flush(); role = now; }
                if (role is not null) { if (_at.Count == 0) Put(here, from); Put(there, to); }
                here = there;
            }
        }
        Flush();
    }

    /// <summary>Where a mesh turns away, between two triangles of one face. Those of two faces that run into each other are as good as one.</summary>
    private void Turns()
    {
        var joined = Shape.Edges.Where(e => e.Kind != EdgeKind.Sharp).SelectMany(e => new[] { (e.FaceA, e.FaceB), (e.FaceB, e.FaceA) }).ToHashSet();
        var up = new int[Shape.Triangles]; for (var t = 0; t < up.Length; t++) up[t] = Math.Sign(Up(t));
        // A triangle without any width has no direction. It is not where something turns.
        bool IsFlat(int t) { Vec At(int k) { var i = 3 * Shape.Corners[3 * t + k]; return new(_q[i], _q[i + 1], _q[i + 2]); } Vec u = At(1) - At(0), v = At(2) - At(0); return Vec.Cross(u, v).Length <= 1e-9 * u.Length * v.Length; }
        var found = new List<(int, int, int, int)>();
        for (var h = 0; h < Shape.Twins.Length; h++)
        {
            var g = Shape.Twins[h]; if (g < h) continue; int face = Shape.FaceOf[h / 3], other = Shape.FaceOf[g / 3]; if (face != other && !joined.Contains((face, other))) continue;
            // Of a part that stands on the plane only the foot is left, and it ends where the rest rises.
            int a = up[h / 3], b = up[g / 3]; if (OnlyStands(face) ? _above[h] == _above[g] : Shape.Closed ? a > 0 == b > 0 : a == b) continue;
            if (!(a == 0 && IsFlat(h / 3) || b == 0 && IsFlat(g / 3))) found.Add((Shape.Corners[h], Shape.Corners[ObjectShape.Next(h)], face, other));
        }
        foreach (var (line, face, other) in ObjectShape.Joined(found))
        {
            foreach (var corner in line) for (var k = 0; k < 3; k++) _run.Add(_q[3 * corner + k]);
            Add(StrokeRole.Outline, face, other, -1, null);
        }
    }

    /// <summary>The object cut once more, at the far end.</summary>
    private void End()
    {
        double low = double.MaxValue, high = double.MinValue; for (var i = 2; i < _q.Length; i += 3) { low = Math.Min(low, _q[i]); high = Math.Max(high, _q[i]); }
        if (low >= _view.Far - _tolerance || high <= _view.Far + _tolerance) return;
        foreach (var loop in new ShapeInView(Shape, _to, _view with { Cut = _view.Far, Far = double.NegativeInfinity, CutOnly = true }, _tools, true, _clear).Regions.SelectMany(r => r.Loops))
            foreach (var (from, to, curves) in loop.Runs)
            {
                var (points, face) = (loop.Points, loop.Faces[from]); if (face < 0) continue; // the border of the crop is no line
                if (curves.Length > 0) { Draw(StrokeRole.End, face, curves); continue; }
                for (var i = from; i <= to; i++) { var k = 2 * i % points.Length; _run.Add(points[k]); _run.Add(points[k + 1]); _run.Add(_view.Far); }
                Add(StrokeRole.End, face, -1, -1, null);
            }
    }

    /// <summary>Keeps what of the line lies in the view: below the plane, above the far one and within the crop. A line that leaves ends exactly at the
    /// border. One that runs along it, within the tolerance, stays. What goes straight up or down is only a place in the drawing, and a line ends there.</summary>
    /// <param name="curve">The one it follows, when that is bent.</param>
    private void Add(StrokeRole role, int faceA, int faceB, int edge, CurveData? curve)
    {
        if (curve is not null) _tools.Curve.Bind(curve);
        var turns = curve is null ? [] : Backs(); var run = new List<double>(); var along = new List<double>();
        for (var i = 3; i < _run.Count; i += 3)
        {
            Vec from = new(_run[i - 3], _run[i - 2], _run[i - 1]), to = new(_run[i], _run[i + 1], _run[i + 2]), way = to - from; double t0 = 0, t1 = 1; int enter = -1, leave = -1;
            if (Math.Abs(way.X) + Math.Abs(way.Y) <= Same) { if (Math.Abs(way.Z) > Same) Flush(); continue; }
            for (var b = 0; b < 6 && t1 > t0; b++)
            {
                double x = Inside(b, from), y = Inside(b, to), t = x / (x - y);
                if (x < -_tolerance) { if (!(y > 0)) t0 = 1; else if (t > t0) (t0, enter) = (t, b); }
                else if (y < -_tolerance) { if (!(x > 0)) t1 = 0; else if (t < t1) (t1, leave) = (t, b); }
            }
            if (!(t1 > t0)) { Flush(); continue; }
            if (enter >= 0 || turns.Contains(i / 3 - 1)) Flush();
            if (run.Count == 0) Point(t0, enter, 0);
            Point(t1, leave, 1);
            if (leave >= 0) Flush();

            void Point(double t, int border, int end)
            {
                var p = from + way * t;
                if (curve is not null)
                {
                    var at = _at[i / 3 - 1 + end]; if (border >= 0) { at = FaceTracer.Root(s => Inside(border, OnCurve(s)), _at[i / 3 - end], at, 1e-6 * _tolerance); p = OnCurve(at); }
                    along.Add(at);
                }
                run.Add(p.X); run.Add(p.Y); run.Add(p.Z);
            }
        }
        Flush(); _run.Clear(); _at.Clear();

        double Inside(int border, Vec p) => border switch { 0 => p.X - _view.X0, 1 => _view.X1 - p.X, 2 => p.Y - _view.Y0, 3 => _view.Y1 - p.Y, 4 => _view.Cut - p.Z, _ => p.Z - _view.Far };
        void Flush()
        {
            var points = run.ToArray(); var at = along.ToArray(); run.Clear(); along.Clear(); if (points.Length == 0 || Stroke.IsPlace(points, _tolerance)) return;
            double length = 0, near = points[2];
            for (var i = 3; i < points.Length; i += 3)
            {
                double x = points[i] - points[i - 3], y = points[i + 1] - points[i - 2], z = points[i + 2] - points[i - 1];
                length += Math.Sqrt(x * x + y * y + z * z); near = Math.Max(near, points[i + 2]);
            }
            // A curve that is seen from its side is as good as a straight line.
            var line = IntervalPolicy.LineTolerance(_view.Mesh); var bent = curve is not null && !(Stroke.IsStraight(points, line) && Stroke.IsStraight(Stroke.Closer(at, t => { var p = OnCurve(t); return (p.X, p.Y, p.Z); }), line));
            _strokes.Add(new(points, role, faceA, faceB, edge, bent ? curve : null, bent ? at : null, near, length));
        }
    }

    private Vec OnCurve(double at) { _tools.Curve.At(at, 0); return InView(_tools.Curve.P); }

    /// <summary>A curve can turn back in the drawing, like a ring that is seen from its side. It becomes two lines there. Gives each such place a point.</summary>
    /// <returns>Their numbers.</returns>
    private List<int> Backs()
    {
        var found = new List<int>(); double x = 0, y = 0; var since = 0;
        for (var i = 1; i < _at.Count; i++)
        {
            double u = _run[3 * i] - _run[3 * i - 3], v = _run[3 * i + 1] - _run[3 * i - 2]; if (Math.Abs(u) + Math.Abs(v) <= Same) continue;
            if (u * x + v * y >= 0) { (x, y, since) = (u, v, i - 1); continue; }
            var on = _x * x + _y * y; var at = FaceTracer.Root(t => { _tools.Curve.At(t, 1); return Vec.Dot(_tools.Curve.D, on); }, _at[since], _at[i], 0);
            if (!(at > _at[since] && at < _at[i])) at = _at[i - 1];
            for (i = since + 1; _at[i] < at; i++) { }
            if (_at[i] > at) { var p = OnCurve(at); _at.Insert(i, at); _run.InsertRange(3 * i, [p.X, p.Y, p.Z]); }
            found.Add(i); x = y = 0;
        }
        return found;
    }
}
