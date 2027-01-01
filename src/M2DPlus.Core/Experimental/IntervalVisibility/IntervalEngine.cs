using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static System.Numerics.Vector;
using Lanes = System.Numerics.Vector<long>;
using Triangle = M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer.Triangle;
using V = System.Numerics.Vector<double>;

namespace M2DPlus.Core.Experimental.IntervalVisibility;

/// <summary>One line to classify, in view space: X right, Y up, larger Z nearer the viewer.</summary>
/// <param name="Points">xyz of each vertex. One vertex is a point, which gets a single piece.</param>
/// <param name="FaceA">A face this line lies on, or -1 when that is not known: it may then lie on any of them.</param>
/// <param name="OwnError">How far the line and its own faces' facets may disagree, square to the facet. An edge's own faces
/// hide it only when they are further in front than this.</param>
/// <param name="Outline">Its own face turns away from the viewer here, so next to the line that face lies on one side only. It hides the line
/// only where it is in front of both its sides too, OwnError away. Not for an outline along a sharp edge, where the face ends.</param>
public readonly record struct IntervalLine(double[] Points, int FaceA = -1, int FaceB = -1, double OwnError = 0, bool Outline = false);

/// <summary>From and To are fractions of the line's own 3D length.</summary>
public readonly record struct IntervalPiece(int Line, double From, double To, bool Visible);

/// <param name="EstimatedBytes">Triangles, the tree over them and the pieces. The same for every thread count.</param>
/// <param name="Visits">Nodes and groups of triangles that the lines went to: the work, however fast it was done.</param>
public sealed record IntervalResult(IntervalPiece[] Pieces, long EstimatedBytes, long Visits);

/// <summary>
/// Hidden stretches of straight segments, computed directly. A triangle hides a segment where four linear conditions hold
/// (inside its three sides, more than a little in front); the hidden set is the union of those stretches. No pixels, no samples.
///
/// Every line is solved on its own. It goes down a tree of boxes to the triangles near it, and each of those takes away what it hides,
/// until nothing of the line is left or there are no more triangles. Threads share only the tree, which no longer changes by then.
///
/// What hides a line is decided for each triangle and line on their own (<see cref="Worker"/>.Hide); only an outline's own face is taken as a whole
/// (HideOutlines). The tree only leaves out triangles that do not reach the line, so another surface in front never brings a line back.
///
/// No result depends on the order of work: the union of some stretches is the same in any order.
/// </summary>
public sealed partial class IntervalEngine
{
    /// <summary>
    /// The tolerance shrinks where a line sinks into a face at an angle: by the depth it gains over this many tolerances of its length.
    /// An edge that goes behind a face then disappears where it meets the face, while one that lies along it stays. The rule looks only
    /// at the face's plane, so it does not matter how the face is cut into triangles or what else is in front of the line.
    /// Measured on the test house: 1 leaves a stub at many corners; from 15 up nearly flush edges are lost; 4 to 10 score the same.
    /// </summary>
    private const double Reach = 4;
    /// <summary>Lines that a thread takes at a time.</summary>
    private const int Share = 16;

    private readonly Triangle[] _source;
    private readonly IReadOnlyList<IntervalLine> _lines;
    private readonly double _tolerance;
    private readonly CancellationToken _token;
    private readonly ParallelOptions _options;
    private readonly long _budget;
    private long _bytes;

    private double _ox, _oy; // the middle of the drawing. Everything is relative to it, so that survey coordinates cost no precision.
    private double _x0, _y0, _x1, _y1; // the drawing, from there
    private double _eps; // rounding allowance, sideways

    /// <param name="tolerance">A surface this little in front of a line that runs along it is flush, and hides nothing.</param>
    /// <param name="budgetBytes">Working memory beyond the caller's triangles and lines. Exceeding it throws <see cref="MemoryRefusal"/>.</param>
    public static IntervalResult Solve(Triangle[] triangles, IReadOnlyList<IntervalLine> lines, double tolerance, int threads,
        long budgetBytes = long.MaxValue, CancellationToken token = default)
    {
        if (!(tolerance > 0) || threads < 1) throw new ArgumentOutOfRangeException(nameof(tolerance));
        token.ThrowIfCancellationRequested();
        return lines.Count == 0 ? new([], 0, 0) : new IntervalEngine(triangles, lines, tolerance, threads, budgetBytes, token).Run();
    }

    private IntervalEngine(Triangle[] triangles, IReadOnlyList<IntervalLine> lines, double tolerance, int threads, long budget, CancellationToken token)
    {
        _source = triangles; _lines = lines; _tolerance = tolerance; _token = token; _budget = budget;
        _options = new() { MaxDegreeOfParallelism = threads, CancellationToken = token };
    }

    private IntervalResult Run()
    {
        // A few hundred triangles and points are done before another thread has started.
        _options.MaxDegreeOfParallelism = (int)Math.Min(_options.MaxDegreeOfParallelism, 1 + (_source.Length + Measure()) / 256);
        var tree = BuildTree();
        var found = new IntervalPiece[(_lines.Count + Share - 1) / Share][]; var next = -1; long visits = 0;
        Parallel.For(0, Math.Min(_options.MaxDegreeOfParallelism, found.Length), _options, _ =>
        {
            var worker = new Worker(this);
            for (int i; (i = Interlocked.Increment(ref next)) < found.Length;) found[i] = worker.Run(i * Share, Math.Min((i + 1) * Share, _lines.Count));
            Interlocked.Add(ref visits, worker.Visits);
        });
        long count = 0; foreach (var some in found) count += some.Length;
        Charge(count, Unsafe.SizeOf<IntervalPiece>());
        var pieces = new IntervalPiece[count]; var at = 0;
        foreach (var some in found) { some.CopyTo(pieces, at); at += some.Length; }
        _token.ThrowIfCancellationRequested();
        return new(pieces, tree + count * Unsafe.SizeOf<IntervalPiece>(), visits);
    }

    /// <summary>The extent of the drawing. Checks the lines on the way, and returns how many points they have.</summary>
    private long Measure()
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, aside = 0; var i = 0; long points = 0;
        foreach (var line in _lines)
        {
            if (line.Points is not { Length: > 0 } p || p.Length % 3 != 0) throw new ArgumentException($"line {i} needs three coordinates for each vertex", "lines");
            for (var k = 0; k < p.Length; k += 3)
            {
                double x = p[k], y = p[k + 1];
                if (!double.IsFinite(x + y + p[k + 2])) throw new NotSupportedException("a line has no finite coordinates");
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
            }
            if (line.Outline) aside = Math.Max(aside, line.OwnError);
            i++; points += p.Length / 3;
        }
        _eps = Math.Max(_tolerance * 1e-4, Math.Max(x1 - x0, y1 - y0) * 1e-12);
        _ox = (x0 + x1) / 2; _oy = (y0 + y1) / 2; var wide = aside + _eps * 4; // the sides of an outline count too
        _x0 = x0 - _ox - wide; _x1 = x1 - _ox + wide; _y0 = y0 - _oy - wide; _y1 = y1 - _oy + wide;
        return points;
    }

    private void Charge(long bytes)
    {
        if (Interlocked.Add(ref _bytes, bytes) > _budget)
            throw new MemoryRefusal("memory admission: hidden-line work exceeds the projection budget");
    }
    /// <summary>Counts in 64 bits before anything is allocated: a large scene must be refused, never wrap round.</summary>
    private void Charge(long count, int size)
    {
        if (count > Array.MaxLength) throw new MemoryRefusal("memory admission: hidden-line work exceeds the projection budget");
        Charge(count * size);
    }
    private void Release(long bytes) => Interlocked.Add(ref _bytes, -bytes);
    /// <summary>Adds to a list, counting its growth against the budget before the list allocates.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Add<T>(List<T> list, T item)
    {
        if (list.Count == list.Capacity) Grow(list);
        list.Add(item);
    }
    private void Grow<T>(List<T> list)
    {
        long old = list.Capacity, size = Math.Min(Math.Max(4, old * 2), Array.MaxLength);
        Charge(size * Unsafe.SizeOf<T>()); list.Capacity = (int)size; Release(old * Unsafe.SizeOf<T>()); // both exist while it copies
    }

    /// <summary>The bits of the lanes that are set, the first lane lowest.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Bits(Lanes lanes) => V.Count switch
    {
        2 => lanes.AsVector128().ExtractMostSignificantBits(),
        4 => lanes.AsVector256().ExtractMostSignificantBits(),
        _ => (uint)lanes.AsVector512().ExtractMostSignificantBits()
    };
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Larger(V a, V b) => ConditionalSelect(GreaterThan(a, b), a, b);

    /// <summary>Where a few segments in a row lie: in an upright box, and in an oblong along them, which on a slant is much narrower.</summary>
    private readonly struct Zone
    {
        private readonly V _x0, _x1, _y0, _y1, _low; // the box, and the lowest point
        private readonly V _mx, _my, _ux, _uy, _vx, _vy; // the oblong: its middle, and from there to the middle of its end and of its side
        private readonly V _nx, _ny, _nc, _half; // across the oblong: the distance from its axis is nx x + ny y + nc, and half its width

        /// <param name="ux">With uy, the direction along the segments.</param>
        public Zone(Extent x, Extent y, double low, double ux, double uy, Extent along, Extent across, double margin)
        {
            _x0 = new(x.Low - margin); _x1 = new(x.High + margin); _y0 = new(y.Low - margin); _y1 = new(y.High + margin); _low = new(low);
            double u = along.Middle, v = across.Middle, length = along.Half + margin, width = across.Half + margin;
            _mx = new(u * ux - v * uy); _my = new(u * uy + v * ux); _ux = new(ux * length); _uy = new(uy * length); _vx = new(-uy * width); _vy = new(ux * width);
            _nx = new(-uy); _ny = new(ux); _nc = new(-v); _half = new(width);
        }

        /// <summary>The boxes that reach both, and that reach above the lowest point.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Lanes Touches(in Node n)
        {
            V half = new(.5), x = (n.X0 + n.X1) * half, y = (n.Y0 + n.Y1) * half, w = (n.X1 - n.X0) * half, h = (n.Y1 - n.Y0) * half;
            return LessThanOrEqual(n.X0, _x1) & GreaterThanOrEqual(n.X1, _x0) & LessThanOrEqual(n.Y0, _y1) & GreaterThanOrEqual(n.Y1, _y0) & GreaterThan(n.Z1, _low)
                & LessThanOrEqual(Abs(_nx * x + _ny * y + _nc), _half + Abs(_nx) * w + Abs(_ny) * h);
        }
        /// <summary>The triangles that do.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Lanes Touches(in Group f) =>
            LessThanOrEqual(f.X0, _x1) & GreaterThanOrEqual(f.X1, _x0) & LessThanOrEqual(f.Y0, _y1) & GreaterThanOrEqual(f.Y1, _y0) & GreaterThan(f.Z1, _low)
                & GreaterThanOrEqual(Most(f.Ax, f.Ay) + f.Ac, V.Zero) & GreaterThanOrEqual(Most(f.Bx, f.By) + f.Bc, V.Zero) & GreaterThanOrEqual(Most(f.Cx, f.Cy) + f.Cc, V.Zero)
                & GreaterThan(Most(f.A, f.B) + f.C, _low);
        /// <summary>The largest value of a x + b y over the oblong.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private V Most(V a, V b) => a * _mx + b * _my + Abs(a * _ux + b * _uy) + Abs(a * _vx + b * _vy);
    }
    private struct Extent()
    {
        public double Low = double.MaxValue, High = double.MinValue;
        public readonly double Middle => (Low + High) / 2;
        public readonly double Half => (High - Low) / 2;
        public void Add(double value) { Low = Math.Min(Low, value); High = Math.Max(High, value); }
    }

    // What runs for every triangle or segment is compiled fully at once. While .NET profiles it first, its shared counters make many threads
    // slower than one, and the first drawing would be over before the fast code is there.
    private sealed class Worker(IntervalEngine e)
    {
        private struct Segment
        {
            public double X, Y, Z, Dx, Dy, Dz;
            /// <summary>What the tolerance loses for each unit of depth the segment gains against a face: see IntervalEngine.Reach.</summary>
            public double Reach;
            /// <summary>For an outline, its error over its length in the drawing: (-Dy, Dx) times this is the step to one side. 0 for other lines.</summary>
            public double Aside;
            /// <summary>All before Lo and behind Hi is hidden.</summary>
            public double Lo, Hi;
        }
        public long Visits;
        private readonly Segment[] _run = new Segment[16]; // segments in a row, which look for their triangles together
        private readonly List<(int Segment, double A, double B)> _inside = []; // hidden between Lo and Hi
        private readonly List<(int Segment, double At, int Place, int Change)> _own = []; // where own facets begin and end: on an outline (0), on its sides (1 and 2)
        private readonly List<IntervalPiece> _pieces = [];
        private readonly int[] _stack = new int[32 * V.Count]; // a tree of 2 ^ 32 triangles has at most 32 levels
        private double _error, _faceA, _faceB; // of the line

        public IntervalPiece[] Run(int from, int to)
        {
            _pieces.Clear();
            for (var i = from; i < to; i++) Line(i);
            e.Charge(_pieces.Count, Unsafe.SizeOf<IntervalPiece>());
            return [.. _pieces];
        }

        /// <summary>Visible and hidden pieces of one line. Gaps far below the tolerance are rounding, not visibility.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Line(int index)
        {
            var line = e._lines[index]; var p = line.Points; int count = Math.Max(1, p.Length / 3 - 1); double total = 0;
            for (var s = 0; s < count; s++) total += Length(p, s);
            _error = line.OwnError; _faceA = line.FaceA; _faceB = line.FaceB;
            // At most a tenth, or a line shorter than the rounding gap could never be hidden.
            double least = Math.Min(Math.Max(e._eps * 10, e._tolerance * 1e-2) / total, .1), cursor = 0, done = 0, from = 0, to = double.NegativeInfinity;
            for (var first = 0; first < count; first += _run.Length)
            {
                e._token.ThrowIfCancellationRequested();
                var n = Math.Min(_run.Length, count - first); _inside.Clear(); _own.Clear();
                Search(Load(line, first, n), n);
                if (_own.Count > 0) HideOutlines();
                // A point has no length: any triangle in front hides it.
                if (!(total > 0)) { e.Add(_pieces, new(index, 0, 1, _run[0].Lo < _run[0].Hi)); return; }
                _inside.Sort(); var next = 0;
                for (var i = 0; i < n; i++)
                {
                    double share = Length(p, first + i) / total, lo = _run[i].Lo, hi = _run[i].Hi;
                    if (lo >= hi) lo = hi = 1;
                    if (lo > 0) Hidden(0, lo, share);
                    for (; next < _inside.Count && _inside[next].Segment == i; next++) if (_inside[next].A < hi) Hidden(_inside[next].A, _inside[next].B, share);
                    if (hi < 1) Hidden(hi, 1, share);
                    done += share;
                }
            }
            Close();
            if (cursor < 1) e.Add(_pieces, new(index, cursor, 1, true));

            // The stretches come in order. One that begins where another ends carries it on.
            void Hidden(double a, double b, double share)
            {
                double u = done + a * share, v = done + b * share;
                if (u > to + least) { Close(); from = u; to = v; } else if (v > to) to = v;
            }
            void Close()
            {
                double u = from <= least ? 0 : from, v = to >= 1 - least ? 1 : to;
                if (!(v - u > least)) return;
                if (u > cursor) e.Add(_pieces, new(index, cursor, u, true));
                e.Add(_pieces, new(index, u, v, false)); cursor = v;
            }
        }
        private static (int Start, int End) Ends(double[] p, int segment) => (segment * 3, p.Length > 3 ? segment * 3 + 3 : 0);
        private static double Length(double[] p, int segment)
        {
            var (k, l) = Ends(p, segment); double dx = p[l] - p[k], dy = p[l + 1] - p[k + 1], dz = p[l + 2] - p[k + 2];
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        /// <summary>Takes up n segments of a line.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private Zone Load(in IntervalLine line, int first, int n)
        {
            var p = line.Points; Extent x = new(), y = new(), z = new(), along = new(), across = new();
            int a = Ends(p, first).Start, b = Ends(p, first + n - 1).End; double ux = p[b] - p[a], uy = p[b + 1] - p[a + 1], chord = Math.Sqrt(ux * ux + uy * uy);
            (ux, uy) = chord > 0 ? (ux / chord, uy / chord) : (1, 0);
            for (var i = 0; i < n; i++)
            {
                var (k, l) = Ends(p, first + i); ref var g = ref _run[i];
                g.X = p[k] - e._ox; g.Y = p[k + 1] - e._oy; g.Z = p[k + 2]; g.Dx = p[l] - p[k]; g.Dy = p[l + 1] - p[k + 1]; g.Dz = p[l + 2] - p[k + 2];
                double flat = Math.Sqrt(g.Dx * g.Dx + g.Dy * g.Dy), length = Length(p, first + i);
                g.Reach = length > 0 ? e._tolerance * Reach / length : 0; g.Aside = line.Outline && flat > 0 ? line.OwnError / flat : 0; g.Lo = 0; g.Hi = 1;
                Add(g.X, g.Y, g.Z); Add(g.X + g.Dx, g.Y + g.Dy, g.Z + g.Dz);
            }
            return new(x, y, z.Low, ux, uy, along, across, e._eps * 2 + (line.Outline ? line.OwnError : 0));
            void Add(double px, double py, double pz) { x.Add(px); y.Add(py); z.Add(pz); along.Add(px * ux + py * uy); across.Add(py * ux - px * uy); }
        }

        /// <summary>Goes down the tree to the triangles near the segments, which take away what they hide.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Search(in Zone zone, int n)
        {
            var groups = e._groups; var nodes = e._nodes; if (groups.Length == 0) return;
            var left = (1u << n) - 1; // segments of which something still shows
            var stack = _stack; var top = 1; stack[0] = groups.Length + nodes.Length - 1;
            while (top > 0)
            {
                var at = stack[--top]; Visits++;
                if (at >= groups.Length)
                {
                    ref var node = ref nodes[at - groups.Length];
                    for (var hit = Bits(zone.Touches(node)); hit != 0; hit &= hit - 1) stack[top++] = node.First + BitOperations.TrailingZeroCount(hit);
                    continue;
                }
                ref var group = ref groups[at];
                var near = zone.Touches(group);
                if (near == Lanes.Zero) continue;
                for (var some = left; some != 0; some &= some - 1)
                {
                    var i = BitOperations.TrailingZeroCount(some); Hide(group, near, i);
                    if (_run[i].Lo >= _run[i].Hi && (left &= ~(1u << i)) == 0) return;
                }
            }
        }

        /// <summary>Takes away what the triangles of a group hide of a segment. Only the near ones count, or a triangle's place in the tree would matter.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Hide(in Group f, Lanes near, int i)
        {
            ref var g = ref _run[i]; V d = f.A * g.Dx + f.B * g.Dy - new V(g.Dz), tolerance = new(e._tolerance);
            // The angle of a facet is not the angle of the curved face it stands for, so an own face keeps the whole tolerance.
            var own = !(_error > 0) ? Lanes.Zero : _faceA < 0 ? Lanes.AllBitsSet : Vector.Equals(f.Face, new V(_faceA)) | Vector.Equals(f.Face, new V(_faceB));
            var least = Larger(f.Least, ConditionalSelect(own, tolerance, tolerance - Abs(d) * g.Reach));
            var over = Over(f, g, 0, d, least, out var a, out var b) & Bits(near); var mine = Bits(own & near);
            if (mine != 0 && g.Aside > 0)
            {
                Note(i, 0, over & mine, a, b);
                Note(i, 1, Over(f, g, g.Aside, d, least, out var u, out var v) & mine, u, v);
                Note(i, 2, Over(f, g, -g.Aside, d, least, out u, out v) & mine, u, v);
            }
            else if ((over & mine) != 0) HideOwn(f, i, over & mine, d, least, a, b);
            Take(i, over & ~mine, a, b);
        }
        /// <summary>
        /// The stretches of a segment, moved aside, where each triangle lies over it and more than least in front. A stretch without length is none.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint Over(in Group f, in Segment g, double aside, V d, V least, out V a, out V b)
        {
            a = V.Zero; b = V.One;
            double x0 = g.X - g.Dy * aside, y0 = g.Y + g.Dx * aside, x1 = x0 + g.Dx, y1 = y0 + g.Dy; V x = new(x0), y = new(y0), gap = f.A * x + f.B * y + f.C - new V(g.Z);
            // First without a division: where both ends are outside on the same side, nothing between them is inside.
            var some = LessThanOrEqual(f.X0, new V(Math.Max(x0, x1))) & GreaterThanOrEqual(f.X1, new V(Math.Min(x0, x1)))
                & LessThanOrEqual(f.Y0, new V(Math.Max(y0, y1))) & GreaterThanOrEqual(f.Y1, new V(Math.Min(y0, y1))) & (GreaterThan(gap, least) | GreaterThan(gap + d, least));
            if (some == Lanes.Zero) return 0;
            V ta = f.Ax * x + f.Ay * y + f.Ac, da = f.Ax * g.Dx + f.Ay * g.Dy, tb = f.Bx * x + f.By * y + f.Bc, db = f.Bx * g.Dx + f.By * g.Dy, tc = f.Cx * x + f.Cy * y + f.Cc, dc = f.Cx * g.Dx + f.Cy * g.Dy;
            some &= Anywhere(ta, da) & Anywhere(tb, db) & Anywhere(tc, dc);
            if (some == Lanes.Zero) return 0;
            Cut(gap - least, d, ref a, ref b); Cut(ta, da, ref a, ref b); Cut(tb, db, ref a, ref b); Cut(tc, dc, ref a, ref b);
            // The widened sides of a sharp corner meet far beyond it.
            if (g.Dx != 0) { V dx = new(g.Dx); Cut(x - f.X0, dx, ref a, ref b); Cut(f.X1 - x, -dx, ref a, ref b); }
            if (g.Dy != 0) { V dy = new(g.Dy); Cut(y - f.Y0, dy, ref a, ref b); Cut(f.Y1 - y, -dy, ref a, ref b); }
            return Bits(some & LessThan(a, b));
        }
        /// <summary>Whether value + t * slope is not negative at an end. Where the slope is 0, that is the whole answer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Lanes Anywhere(V value, V slope) => GreaterThanOrEqual(value, V.Zero) | GreaterThanOrEqual(value + slope, V.Zero);
        /// <summary>Keeps the part of a..b where value + t * slope is not negative.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Cut(V value, V slope, ref V a, ref V b)
        {
            var t = -value / slope;
            a = ConditionalSelect(GreaterThan(slope, V.Zero) & GreaterThan(t, a), t, a);
            b = ConditionalSelect(LessThan(slope, V.Zero) & LessThan(t, b), t, b);
        }
        /// <summary>Takes the stretches a..b away from a segment.</summary>
        private void Take(int i, uint lanes, V a, V b)
        {
            for (; lanes != 0; lanes &= lanes - 1)
            {
                var k = BitOperations.TrailingZeroCount(lanes); double from = a[k], to = b[k]; ref double lo = ref _run[i].Lo, hi = ref _run[i].Hi;
                if (from <= lo) lo = Math.Max(lo, to);
                if (to >= hi) hi = Math.Min(hi, from);
                else if (from > lo) e.Add(_inside, (i, from, to));
            }
        }
        /// <summary>
        /// An own facet hides an edge only where the edge is further from the facet's plane than its error, or deeper than its lowest corner.
        /// Without the corner, a facet near an outline, which is steep, would let lines far below it show. The outline itself: see HideOutlines.
        /// </summary>
        private void HideOwn(in Group f, int i, uint lanes, V d, V least, V a, V b)
        {
            ref var g = ref _run[i]; V error = new(_error), slope = SquareRoot(V.One + f.A * f.A + f.B * f.B), z = new(g.Z);
            Further(f.A * g.X + f.B * g.Y + f.C - z - Larger(least, error * slope), d, a, b);
            Further(f.Z0 - error - z, new V(-g.Dz), a, b);
            void Further(V value, V by, V from, V to)
            {
                var some = Anywhere(value, by); Cut(value, by, ref from, ref to);
                Take(i, lanes & Bits(some & LessThan(from, to)), from, to);
            }
        }
        private void Note(int i, int place, uint lanes, V a, V b)
        {
            for (; lanes != 0; lanes &= lanes - 1)
            { var k = BitOperations.TrailingZeroCount(lanes); e.Add(_own, (i, a[k], place, 1)); e.Add(_own, (i, b[k], place, -1)); }
        }
        /// <summary>
        /// Next to an outline its own face lies on one side only, but a facet there can reach over the line and end well above it. So its own
        /// face hides it only where it is in front of the line and of both its sides, just further out than such a facet can reach.
        /// Nothing about the facet itself tells the two apart: on a slope, one that is far in front can have its plane and its lowest corner near the line.
        /// </summary>
        private void HideOutlines()
        {
            _own.Sort(); Span<int> count = stackalloc int[3]; count.Clear(); double from = 0; var hidden = false;
            foreach (var (segment, at, place, change) in _own)
            {
                count[place] += change; var all = count[0] > 0 && count[1] > 0 && count[2] > 0;
                if (all && !hidden) from = at; else if (hidden && !all) e.Add(_inside, (segment, from, at));
                hidden = all;
            }
        }
    }
}
