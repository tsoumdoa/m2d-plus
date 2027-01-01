using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Triangle = M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer.Triangle;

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

/// <param name="EstimatedBytes">Triangles, segments and cell lists. The same for every thread count.</param>
/// <param name="Cells">Parts of the drawing that need work: how finely it can be shared between threads.</param>
public sealed record IntervalResult(IntervalPiece[] Pieces, long EstimatedBytes, int Cells);

/// <summary>
/// Hidden stretches of straight segments, computed directly. A triangle hides a segment where four linear conditions hold
/// (inside its three sides, more than a little in front); the hidden set is the union of those stretches. No pixels, no samples.
///
/// The work is a divide and conquer over the segments in the drawing plane (after Warnock). A node holds the segment portions
/// in a box and every triangle that can still hide one of them. A triangle that covers the whole box throws out all triangles
/// and portions behind it, so work ends at the first solid layer rather than going through the scene.
///
/// What hides a line is decided for each triangle and line on their own (<see cref="Worker"/>.Leaf); only an outline's own face is taken as a whole
/// (HideOutline). Everything that skips work only leaves out what a kept triangle hides as well, so another surface in front never brings a line back.
///
/// No result depends on the order of work: every choice breaks ties on index, and unions are taken on sorted stretches.
/// </summary>
public sealed partial class IntervalEngine
{
    private struct Tri
    {
        // Three sides as signed distances (positive inside), then the plane z = A x + B y + C.
        public double Ax, Ay, Ac, Bx, By, Bc, Cx, Cy, Cc, A, B, C, X0, X1, Y0, Y1, Z1;
        /// <summary>Vertical distance that means nothing on this slope.</summary>
        public double Least;
        /// <summary>Vertical distance per unit square to the plane.</summary>
        public double Slope;
        public int Face;
        public bool Steep;
        public readonly bool Dropped => !(X0 < X1);
    }
    private struct Segment
    {
        public double X, Y, Z, Dx, Dy, Dz, OwnError;
        /// <summary>For an outline, its error over its length in the drawing: (-Dy, Dx) times this is the step to one side. 0 for other lines.</summary>
        public double Aside;
        public int FaceA, FaceB;
    }
    /// <summary>The stretch T0..T1 of a segment.</summary>
    internal struct Part { public int Segment; public double T0, T1; }
    /// <summary>The nearest triangle that covers a whole box, by its lowest depth there.</summary>
    private struct Cover { public double Z; public int Tri; public static readonly Cover None = new() { Z = double.MinValue, Tri = -1 }; }
    private readonly record struct Box(double X0, double Y0, double X1, double Y1);

    internal static int TriangleBytes => Unsafe.SizeOf<Tri>();
    private const int Chunk = 8192;
    private const int SegmentChunk = 1024;
    /// <summary>
    /// The tolerance shrinks where a line sinks into a face at an angle: by the depth it gains over this many tolerances of its length.
    /// An edge that goes behind a face then disappears where it meets the face, while one that lies along it stays. The rule looks only
    /// at the face's plane, so it does not matter how the face is cut into triangles or what else is in front of the line.
    /// Measured on the test house: 1 leaves a stub at many corners; from 15 up nearly flush edges are lost; 4 to 10 score the same.
    /// </summary>
    private const double Reach = 4;

    private readonly Triangle[] _source;
    private readonly IReadOnlyList<IntervalLine> _lines;
    private readonly double _tolerance;
    private readonly CancellationToken _token;
    private readonly ParallelOptions _options;
    private readonly long _budget;
    private long _bytes;

    private readonly Tri[] _tri;
    private readonly int[] _first; // first segment of each line
    private readonly Segment[] _segments;
    private readonly double _reach; // see Reach
    private double _eps; // rounding allowance, sideways
    private double _wide; // how much wider a box is than the lines in it: rounding, and the step to the sides of an outline
    // The grid that spreads the first cut over the threads.
    private double _x0, _y0, _x1, _y1;
    private double[] _xs = [], _ys = [];
    private int _nx, _ny;

    /// <param name="tolerance">A surface this little in front of a line that runs along it is flush, and hides nothing.</param>
    /// <param name="budgetBytes">Working memory beyond the caller's triangles and lines. Exceeding it throws <see cref="MemoryRefusal"/>.</param>
    public static IntervalResult Solve(Triangle[] triangles, IReadOnlyList<IntervalLine> lines, double tolerance, int threads,
        long budgetBytes = long.MaxValue, CancellationToken token = default, CellCache? cache = null)
    {
        if (!(tolerance > 0) || threads < 1) throw new ArgumentOutOfRangeException(nameof(tolerance));
        token.ThrowIfCancellationRequested();
        if (lines.Count == 0) { cache?.Clear(); return new([], 0, 0); }
        return new IntervalEngine(triangles, lines, tolerance, threads, budgetBytes, token).Run(cache);
    }

    private IntervalEngine(Triangle[] triangles, IReadOnlyList<IntervalLine> lines, double tolerance, int threads, long budget, CancellationToken token)
    {
        _source = triangles; _lines = lines; _tolerance = tolerance; _reach = tolerance * Reach; _token = token; _budget = budget;
        _options = new() { MaxDegreeOfParallelism = threads, CancellationToken = token };
        _first = new int[lines.Count + 1];
        for (var i = 0; i < lines.Count; i++)
            if (lines[i].Points is not { Length: > 0 } p || p.Length % 3 != 0) throw new ArgumentException($"line {i} needs three coordinates for each vertex", nameof(lines));
        for (var i = 0; i < lines.Count; i++) _first[i + 1] = checked(_first[i] + Math.Max(1, lines[i].Points.Length / 3 - 1));
        Charge((long)triangles.Length * TriangleBytes + (long)_first[^1] * Unsafe.SizeOf<Segment>());
        _tri = new Tri[triangles.Length]; _segments = new Segment[_first[^1]];
    }

    private IntervalResult Run(CellCache? cache)
    {
        var (ox, oy) = PrepareSegments();
        var covers = PrepareTriangles(ox, oy);
        var hidden = new List<Part>[(_segments.Length + SegmentChunk - 1) / SegmentChunk];
        var (parts, partStart) = PlaceSegments(covers, hidden);
        var (triangles, triangleStart) = PlaceTriangles(covers, parts, partStart);
        var estimated = checked((long)_tri.Length * TriangleBytes + (long)_segments.Length * Unsafe.SizeOf<Segment>() +
            (long)parts.Length * Unsafe.SizeOf<Part>() + triangles.Length * 4L);

        // Heaviest cells first, handed out one at a time.
        var order = Enumerable.Range(0, _nx * _ny).Where(i => partStart[i + 1] > partStart[i] && triangleStart[i + 1] > triangleStart[i])
            .OrderByDescending(i => (long)(triangleStart[i + 1] - triangleStart[i]) * (4 + partStart[i + 1] - partStart[i])).ThenBy(i => i).ToArray();
        var workers = Enumerable.Range(0, Math.Min(_options.MaxDegreeOfParallelism, order.Length)).Select(_ => new Worker(this)).ToArray();
        var reuse = cache?.Begin(_nx * _ny);
        var next = -1;
        Parallel.For(0, workers.Length, _options, w =>
        {
            for (int i; (i = Interlocked.Increment(ref next)) < order.Length;)
            {
                var c = order[i];
                var ids = triangles.AsSpan(triangleStart[c]..triangleStart[c + 1]);
                var strokes = parts.AsSpan(partStart[c]..partStart[c + 1]);
                if (reuse is null) workers[w].Run(ids, strokes);
                else SolveCell(reuse, workers[w], c, ids, strokes, ox, oy);
            }
        });
        var result = new IntervalResult(Pieces([.. hidden, .. workers.Select(w => w.Hidden)]), estimated, order.Length);
        _token.ThrowIfCancellationRequested();
        if (reuse is not null) cache!.Publish(reuse);
        return result;
    }

    private void Charge(long bytes)
    {
        if (Interlocked.Add(ref _bytes, bytes) > _budget)
            throw new MemoryRefusal("memory admission: hidden-line work exceeds the projection budget");
    }
    /// <summary>Counts in 64 bits before anything is allocated or summed: a large scene must be refused, never wrap round.</summary>
    private void Charge(long count, int size)
    {
        if (count > Array.MaxLength) throw new MemoryRefusal("memory admission: hidden-line work exceeds the projection budget");
        Charge(count * size);
    }
    private static long Total<T>(List<T>[] lists) { long n = 0; foreach (var list in lists) n += list.Count; return n; }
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

    /// <summary>Segments relative to the middle of the drawing, so that survey coordinates cost no precision.</summary>
    private (double X, double Y) PrepareSegments()
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var line in _lines)
            for (var k = 0; k + 2 < line.Points.Length; k += 3)
            {
                double x = line.Points[k], y = line.Points[k + 1];
                if (!double.IsFinite(x + y + line.Points[k + 2])) throw new NotSupportedException("a line has no finite coordinates");
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
            }
        double ox = (x0 + x1) / 2, oy = (y0 + y1) / 2, extent = Math.Max(Math.Max(x1 - x0, y1 - y0), _tolerance);
        _x0 = x0 - ox; _x1 = x1 - ox; _y0 = y0 - oy; _y1 = y1 - oy;
        _eps = Math.Max(_tolerance * 1e-4, extent * 1e-12); _wide = _eps;
        foreach (var line in _lines) if (line.Outline) _wide = Math.Max(_wide, _eps + line.OwnError);
        Parallel.For(0, _lines.Count, _options, i =>
        {
            var line = _lines[i]; var p = line.Points;
            for (int s = _first[i], k = 0; s < _first[i + 1]; s++, k += 3)
            {
                var e = p.Length > 3 ? k + 3 : k; double dx = p[e] - p[k], dy = p[e + 1] - p[k + 1], length = Math.Sqrt(dx * dx + dy * dy);
                _segments[s] = new() { X = p[k] - ox, Y = p[k + 1] - oy, Z = p[k + 2], Dx = dx, Dy = dy, Dz = p[e + 2] - p[k + 2],
                    FaceA = line.FaceA, FaceB = line.FaceB, OwnError = line.OwnError, Aside = line.Outline && length > 0 ? line.OwnError / length : 0 };
            }
        });
        PlaceGrid();
        return (ox, oy);
    }

    /// <summary>
    /// About 256 triangles to a cell. Columns and rows each take an equal share of the linework, not of the width: a few far-away
    /// lines, such as a site boundary round one house, get a few wide cells and leave the others where the drawing is.
    /// </summary>
    private void PlaceGrid()
    {
        var step = _segments.Length / 8192 + 1; var xs = new double[(_segments.Length + step - 1) / step]; var ys = new double[xs.Length];
        for (var i = 0; i < xs.Length; i++)
        {
            ref var g = ref _segments[i * step]; var t = i * .6180339887498949 % 1; // a different place on each line
            xs[i] = g.X + g.Dx * t; ys[i] = g.Y + g.Dy * t;
        }
        Array.Sort(xs); Array.Sort(ys);
        double Middle(double[] v) => Math.Max(v[v.Length * 19 / 20] - v[v.Length / 20], _eps); // nine tenths of the linework lie in this width
        double shape = Math.Sqrt(Math.Clamp(Middle(xs) / Middle(ys), 1e-3, 1e3)), side = Math.Sqrt(_tri.Length / 256.0);
        _xs = Cuts(xs, side * shape, _x0, _x1); _ys = Cuts(ys, side / shape, _y0, _y1);
        _nx = _xs.Length - 1; _ny = _ys.Length - 1;
        double[] Cuts(double[] sorted, double wanted, double from, double to)
        {
            var count = (int)Math.Clamp(Math.Ceiling(wanted), 1, 128); var cuts = new List<double> { from };
            for (var i = 1; i < count; i++) { var at = sorted[(int)((long)sorted.Length * i / count)]; if (at > cuts[^1] + 64 * _eps && at < to - 64 * _eps) cuts.Add(at); }
            cuts.Add(to); return [.. cuts];
        }
    }
    /// <summary>The cell of a coordinate; everything outside the drawing belongs to the outermost cells.</summary>
    private static int Find(double[] cuts, double v)
    {
        int lo = 0, hi = cuts.Length - 2;
        while (lo < hi) { var mid = (lo + hi + 1) >> 1; if (cuts[mid] <= v) lo = mid; else hi = mid - 1; }
        return lo;
    }
    // Every search is widened, so that nothing on a grid line, or beside an outline there, falls between two cells.
    private (int First, int Last) Columns(double x0, double x1) => (Find(_xs, x0 - _wide), Find(_xs, x1 + _wide));
    private (int First, int Last) Rows(double y0, double y1) => (Find(_ys, y0 - _wide), Find(_ys, y1 + _wide));
    private Box Cell(int ix, int iy) => new(_xs[ix] - _wide, _ys[iy] - _wide, _xs[ix + 1] + _wide, _ys[iy + 1] + _wide);

    /// <summary>Fills the triangle table and finds the nearest triangle that covers each whole cell.</summary>
    private Cover[] PrepareTriangles(double ox, double oy)
    {
        var covers = new Cover[_nx * _ny]; Array.Fill(covers, Cover.None);
        double width = Narrowest(_xs), height = Narrowest(_ys);
        Parallel.For(0, (_tri.Length + Chunk - 1) / Chunk, _options, () => (Cover[]?)null, (c, _, mine) =>
        {
            for (int t = c * Chunk, end = Math.Min(_tri.Length, t + Chunk); t < end; t++)
            {
                ref var f = ref _tri[t]; Prepare(_source[t], ox, oy, ref f);
                if (f.Dropped || f.Steep || f.X1 - f.X0 < width || f.Y1 - f.Y0 < height) continue;
                var (left, right) = Columns(f.X0, f.X1); var (bottom, top) = Rows(f.Y0, f.Y1);
                for (var iy = bottom; iy <= top; iy++)
                    for (var ix = left; ix <= right; ix++)
                    {
                        var box = Cell(ix, iy);
                        if (!Covers(f, box)) continue;
                        if (mine is null) { mine = new Cover[covers.Length]; Array.Fill(mine, Cover.None); }
                        Nearer(ref mine[iy * _nx + ix], new() { Z = Lowest(f, box), Tri = t });
                    }
            }
            return mine;
        }, mine =>
        {
            if (mine is null) return;
            lock (covers) for (var i = 0; i < covers.Length; i++) if (mine[i].Tri >= 0) Nearer(ref covers[i], mine[i]);
        });
        return covers;
        static double Narrowest(double[] cuts) { var least = double.MaxValue; for (var i = 1; i < cuts.Length; i++) least = Math.Min(least, cuts[i] - cuts[i - 1]); return least; }
    }

    /// <summary>Segment portions by cell. Portions wholly behind the cell's cover are hidden at once.</summary>
    private (Part[] Parts, int[] Start) PlaceSegments(Cover[] covers, List<Part>[] hidden)
    {
        var found = new List<(int Cell, Part Part)>[hidden.Length];
        Parallel.For(0, found.Length, _options, c =>
        {
            var list = found[c] = []; var gone = hidden[c] = [];
            for (int s = c * SegmentChunk, end = Math.Min(_segments.Length, s + SegmentChunk); s < end; s++)
            {
                ref var g = ref _segments[s];
                var (bottom, top) = Rows(Math.Min(g.Y, g.Y + g.Dy), Math.Max(g.Y, g.Y + g.Dy));
                for (var iy = bottom; iy <= top; iy++)
                {
                    var row = new Part { Segment = s, T0 = 0, T1 = 1 };
                    if (iy > 0) Keep(ref row, g.Y, g.Dy, _ys[iy], true);
                    if (iy < _ny - 1) Keep(ref row, g.Y, g.Dy, _ys[iy + 1], false);
                    if (row.T0 > row.T1) continue;
                    double xa = g.X + g.Dx * row.T0, xb = g.X + g.Dx * row.T1; if (xa > xb) (xa, xb) = (xb, xa);
                    var (left, right) = Columns(xa, xb);
                    for (var ix = left; ix <= right; ix++)
                    {
                        var part = row;
                        if (ix > 0) Keep(ref part, g.X, g.Dx, _xs[ix], true);
                        if (ix < _nx - 1) Keep(ref part, g.X, g.Dx, _xs[ix + 1], false);
                        if (part.T0 > part.T1) continue;
                        var id = iy * _nx + ix;
                        if (covers[id].Tri >= 0 && Behind(_tri[covers[id].Tri], g, part)) Add(gone, part);
                        else Add(list, (id, part));
                    }
                }
            }
        });
        return ByCell(found, h => h.Cell, h => h.Part);
    }

    /// <summary>Triangles by cell, without those behind the cell's cover or behind every segment in it.</summary>
    private (int[] Triangles, int[] Start) PlaceTriangles(Cover[] covers, Part[] parts, int[] partStart)
    {
        var lowest = new double[covers.Length]; var margin = new double[covers.Length];
        for (var c = 0; c < lowest.Length; c++)
        {
            lowest[c] = double.MaxValue;
            foreach (ref readonly var p in parts.AsSpan(partStart[c]..partStart[c + 1]))
            {
                ref var g = ref _segments[p.Segment]; lowest[c] = Math.Min(lowest[c], Lowest(g, p));
                if (covers[c].Tri >= 0) margin[c] = Math.Max(margin[c], Allowance(_tri[covers[c].Tri], g));
            }
        }
        var found = new List<(int Cell, int Tri)>[(_tri.Length + Chunk - 1) / Chunk];
        Parallel.For(0, found.Length, _options, c =>
        {
            var list = found[c] = [];
            for (int t = c * Chunk, end = Math.Min(_tri.Length, t + Chunk); t < end; t++)
            {
                ref var f = ref _tri[t];
                if (f.Dropped || f.X1 < _x0 - _wide || f.X0 > _x1 + _wide || f.Y1 < _y0 - _wide || f.Y0 > _y1 + _wide) continue;
                var (left, right) = Columns(f.X0, f.X1); var (bottom, top) = Rows(f.Y0, f.Y1);
                for (var iy = bottom; iy <= top; iy++)
                    for (var ix = left; ix <= right; ix++)
                    {
                        var id = iy * _nx + ix; var by = covers[id].Tri;
                        if (partStart[id] == partStart[id + 1]) continue;
                        var box = Cell(ix, iy);
                        if (!Touches(f, box) || Highest(f, box) <= lowest[id] || by >= 0 && by != t && Under(f, _tri[by], box, margin[id])) continue;
                        Add(list, (id, t));
                    }
            }
        });
        return ByCell(found, h => h.Cell, h => h.Tri);
    }

    /// <summary>Groups by cell and keeps the order inside each cell.</summary>
    private (TItem[] Items, int[] Start) ByCell<THit, TItem>(List<THit>[] found, Func<THit, int> cell, Func<THit, TItem> item)
    {
        Charge(Total(found), Unsafe.SizeOf<TItem>());
        var start = new int[_nx * _ny + 1];
        foreach (var list in found) { _token.ThrowIfCancellationRequested(); foreach (var hit in list) start[cell(hit) + 1]++; }
        for (var i = 1; i < start.Length; i++) start[i] += start[i - 1];
        var items = new TItem[start[^1]]; var at = start.ToArray();
        foreach (var list in found) { _token.ThrowIfCancellationRequested(); foreach (var hit in list) items[at[cell(hit)]++] = item(hit); }
        foreach (var list in found) Release((long)list.Capacity * Unsafe.SizeOf<THit>()); // the lists end here
        return (items, start);
    }

    /// <summary>The union of the hidden stretches of every segment, then each line's pieces.</summary>
    private IntervalPiece[] Pieces(List<Part>[] hidden)
    {
        Charge(Total(hidden), Unsafe.SizeOf<(double, double)>());
        var start = new int[_segments.Length + 1];
        foreach (var list in hidden) { _token.ThrowIfCancellationRequested(); foreach (var p in list) start[p.Segment + 1]++; }
        for (var i = 1; i < start.Length; i++) start[i] += start[i - 1];
        var stretches = new (double A, double B)[start[^1]]; var at = start.ToArray();
        foreach (var list in hidden) { _token.ThrowIfCancellationRequested(); foreach (var p in list) stretches[at[p.Segment]++] = (p.T0, p.T1); }
        var output = new IntervalPiece[_lines.Count][];
        Parallel.For(0, output.Length, _options, i => output[i] = Pieces(i, stretches, start));
        return output.SelectMany(p => p).ToArray();
    }

    /// <summary>Visible and hidden pieces of one line. Gaps far below the tolerance are rounding, not visibility.</summary>
    private IntervalPiece[] Pieces(int line, (double A, double B)[] stretches, int[] start)
    {
        int from = _first[line], to = _first[line + 1]; double total = 0;
        for (var s = from; s < to; s++) total += Length(s);
        // A point has no length: any triangle in front hides it.
        if (!(total > 0)) return [new(line, 0, 1, start[from] == start[to])];
        // At most a tenth, or a line shorter than the rounding gap could never be hidden.
        double least = Math.Min(Math.Max(_eps * 10, _tolerance * 1e-2) / total, .1), cursor = 0, done = 0;
        List<(double A, double B)> hidden = [];
        for (var s = from; s < to; s++)
        {
            var share = Length(s) / total; var own = stretches.AsSpan(start[s]..start[s + 1]); own.Sort();
            foreach (var (a, b) in own)
            {
                double u = done + a * share, v = done + b * share;
                if (hidden.Count == 0 || u > hidden[^1].B + least) hidden.Add((u, v));
                else if (v > hidden[^1].B) hidden[^1] = (hidden[^1].A, v);
            }
            done += share;
        }
        var pieces = new List<IntervalPiece>();
        foreach (var (a, b) in hidden)
        {
            double u = a <= least ? 0 : a, v = b >= 1 - least ? 1 : b;
            if (v - u <= least) continue;
            if (u > cursor) pieces.Add(new(line, cursor, u, true));
            pieces.Add(new(line, u, v, false)); cursor = v;
        }
        if (cursor < 1) pieces.Add(new(line, cursor, 1, true));
        return pieces.ToArray();
        double Length(int s) { ref var g = ref _segments[s]; return Math.Sqrt(g.Dx * g.Dx + g.Dy * g.Dy + g.Dz * g.Dz); }
    }

    private void Prepare(in Triangle t, double ox, double oy, ref Tri f)
    {
        double ax = t.A.X - ox, ay = t.A.Y - oy, bx = t.B.X - ox, by = t.B.Y - oy, cx = t.C.X - ox, cy = t.C.Y - oy;
        double ux = bx - ax, uy = by - ay, uz = t.B.Z - t.A.Z, vx = cx - ax, vy = cy - ay, vz = t.C.Z - t.A.Z, wx = cx - bx, wy = cy - by;
        var nz = ux * vy - uy * vx;
        double la = Math.Sqrt(ux * ux + uy * uy), lb = Math.Sqrt(wx * wx + wy * wy), lc = Math.Sqrt(vx * vx + vy * vy);
        // Edge-on to the view: narrower than the rounding allowance, it covers nothing its neighbours do not.
        if (!(Math.Abs(nz) > _eps * Math.Max(la, Math.Max(lb, lc))) || !(Math.Min(la, Math.Min(lb, lc)) > 0)) return;
        double sign = Math.Sign(nz), a = -(uy * vz - uz * vy) / nz, b = -(uz * vx - ux * vz) / nz, c = t.A.Z - a * ax - b * ay;
        if (!double.IsFinite(a + b + c)) return;
        (f.Ax, f.Ay, f.Ac) = Side(ax, ay, ux, uy, la * sign);
        (f.Bx, f.By, f.Bc) = Side(bx, by, wx, wy, lb * sign);
        (f.Cx, f.Cy, f.Cc) = Side(cx, cy, -vx, -vy, lc * sign);
        f.A = a; f.B = b; f.C = c; f.Face = t.Face < 0 ? -2 : t.Face; f.Slope = Math.Sqrt(1 + a * a + b * b);
        // On a steep face a tiny sideways error is a large depth, so rounding alone must not hide anything there.
        f.Least = Math.Max(_eps * f.Slope * 2, _tolerance * 1e-3); f.Steep = f.Least > _tolerance;
        f.X0 = Math.Min(ax, Math.Min(bx, cx)) - _eps; f.X1 = Math.Max(ax, Math.Max(bx, cx)) + _eps;
        f.Y0 = Math.Min(ay, Math.Min(by, cy)) - _eps; f.Y1 = Math.Max(ay, Math.Max(by, cy)) + _eps; f.Z1 = Math.Max(t.A.Z, Math.Max(t.B.Z, t.C.Z));
        // Moved out by the rounding allowance, so triangles that share a side overlap instead of leaving a hairline.
        (double, double, double) Side(double px, double py, double dx, double dy, double l)
        { double nx = -dy / l, ny = dx / l; return (nx, ny, _eps - (nx * px + ny * py)); }
    }

    // The largest and smallest value of a x + b y over a box.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Most(double a, double b, in Box q) => a * (a > 0 ? q.X1 : q.X0) + b * (b > 0 ? q.Y1 : q.Y0);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Min(double a, double b, in Box q) => a * (a > 0 ? q.X0 : q.X1) + b * (b > 0 ? q.Y0 : q.Y1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Touches(in Tri f, in Box q) => f.X0 <= q.X1 && f.X1 >= q.X0 && f.Y0 <= q.Y1 && f.Y1 >= q.Y0
        && Most(f.Ax, f.Ay, q) + f.Ac >= 0 && Most(f.Bx, f.By, q) + f.Bc >= 0 && Most(f.Cx, f.Cy, q) + f.Cc >= 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Covers(in Tri f, in Box q) => f.X0 <= q.X0 && f.X1 >= q.X1 && f.Y0 <= q.Y0 && f.Y1 >= q.Y1
        && Min(f.Ax, f.Ay, q) + f.Ac >= 0 && Min(f.Bx, f.By, q) + f.Bc >= 0 && Min(f.Cx, f.Cy, q) + f.Cc >= 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Highest(in Tri f, in Box q) => Math.Min(f.Z1, Most(f.A, f.B, q) + f.C);
    private static double Lowest(in Tri f, in Box q) => Min(f.A, f.B, q) + f.C;
    private static double Lowest(in Segment g, in Part p) => Math.Min(g.Z + g.Dz * p.T0, g.Z + g.Dz * p.T1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Own(in Tri f, in Segment g) => g.OwnError > 0 && (g.FaceA < 0 || f.Face == g.FaceA || f.Face == g.FaceB);
    /// <summary>
    /// How far in front a face that covers a whole box must be before it hides the line there for certain: as the line's own face further
    /// than their errors, and in front of both sides of an outline, whichever face it is. 0 where the tolerance is enough.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double Allowance(in Tri f, in Segment g) => g.Aside > 0 ? _tolerance + g.OwnError * f.Slope : Own(f, g) ? Math.Max(_tolerance, g.OwnError * f.Slope) : 0;
    /// <summary>
    /// The cover hides all that f could hide inside the box, whatever the line. Being in front is not enough where the cover needs a
    /// larger distance than f before it counts: by its slope, by its angle to the line, or for a line here with an allowance
    /// (margin: the largest of those).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Under(in Tri f, in Tri cover, in Box q, double margin)
    {
        double a = cover.A - f.A, b = cover.B - f.B, angle = Math.Min(_tolerance - f.Least, _reach * (Math.Abs(a) + Math.Abs(b)));
        return Min(a, b, q) + (cover.C - f.C) >= Math.Max(Math.Max(margin, cover.Least - f.Least), angle);
    }
    private static void Nearer(ref Cover best, Cover c) { if (c.Z > best.Z || c.Z == best.Z && c.Tri < best.Tri) best = c; }
    /// <summary>The whole portion is hidden by a triangle that covers its box.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Behind(in Tri f, in Segment g, in Part p)
    {
        double at0 = f.A * g.X + f.B * g.Y + f.C - g.Z, d = f.A * g.Dx + f.B * g.Dy - g.Dz, least = Math.Max(_tolerance, Allowance(f, g));
        return at0 + d * p.T0 > least && at0 + d * p.T1 > least;
    }
    /// <summary>Cuts a portion to one side of a grid line. Both sides compute the same parameter, so they meet exactly.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Keep(ref Part p, double x, double d, double line, bool above)
    {
        if (d == 0) { if (above ? x < line : x > line) p.T1 = -1; return; }
        var t = (line - x) / d;
        if (d > 0 == above) { if (t > p.T0) p.T0 = t; } else if (t < p.T1) p.T1 = t;
    }

    // Node and Leaf are compiled fully at once. While .NET profiles them first, its shared counters make many threads slower than one.
    private sealed class Worker(IntervalEngine e)
    {
        public readonly List<Part> Hidden = [];
        public int CellStart;
        // Stacks: each node appends its survivors behind its parent's.
        private int[] _tris = []; private Part[] _parts = [];
        private readonly List<(double A, double B)> _inside = [];
        private readonly List<(double At, int Place, int Change)> _own = []; // where own facets begin and end: on an outline (0), on its sides (1 and 2)

        public void Run(ReadOnlySpan<int> tris, ReadOnlySpan<Part> parts)
        {
            Room(ref _tris, tris.Length); Room(ref _parts, parts.Length);
            tris.CopyTo(_tris); parts.CopyTo(_parts);
            Node(0, tris.Length, 0, parts.Length, 0, long.MaxValue / 4, 0);
        }
        private void Room<T>(ref T[] a, int n)
        {
            if (a.Length >= n) return;
            var size = Math.Max(n, a.Length * 2); var old = a.Length; e.Charge((long)size * Unsafe.SizeOf<T>()); Array.Resize(ref a, size); e.Release((long)old * Unsafe.SizeOf<T>());
        }
        /// <summary>Neighbouring boxes usually follow each other, so most stretches extend one of the last few. Saves memory; the union is the same.</summary>
        private void Hide(int segment, double a, double b)
        {
            var last = CollectionsMarshal.AsSpan(Hidden);
            for (int i = last.Length - 1, end = Math.Max(CellStart, last.Length - 8); i >= end; i--)
            {
                ref var s = ref last[i]; if (s.Segment != segment || a > s.T1 || b < s.T0) continue;
                if (a < s.T0) s.T0 = a; if (b > s.T1) s.T1 = b; return;
            }
            e.Add(Hidden, new() { Segment = segment, T0 = a, T1 = b });
        }

        /// <param name="before">Pairs of a line and a triangle left in the box around this one.</param>
        /// <param name="idle">How many cuts in a row have left more than three quarters of them.</param>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Node(int t0, int t1, int p0, int p1, int depth, long before, int idle)
        {
            e._token.ThrowIfCancellationRequested();
            var tri = e._tri; var segments = e._segments;
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, low = double.MaxValue;
            for (var i = p0; i < p1; i++)
            {
                ref var p = ref _parts[i]; ref var g = ref segments[p.Segment];
                double xa = g.X + g.Dx * p.T0, xb = g.X + g.Dx * p.T1, ya = g.Y + g.Dy * p.T0, yb = g.Y + g.Dy * p.T1;
                x0 = Math.Min(x0, Math.Min(xa, xb)); x1 = Math.Max(x1, Math.Max(xa, xb)); y0 = Math.Min(y0, Math.Min(ya, yb)); y1 = Math.Max(y1, Math.Max(ya, yb));
                low = Math.Min(low, Lowest(g, p));
            }
            var box = new Box(x0 - e._wide, y0 - e._wide, x1 + e._wide, y1 + e._wide);
            Room(ref _tris, checked(t1 + (t1 - t0)));
            var n = t1; var cover = Cover.None;
            for (var i = t0; i < t1; i++)
            {
                var id = _tris[i]; ref var f = ref tri[id];
                if (!Touches(f, box) || Highest(f, box) <= low) continue;
                _tris[n++] = id;
                if (!f.Steep && Covers(f, box)) Nearer(ref cover, new() { Z = Lowest(f, box), Tri = id });
            }
            if (n == t1) return;
            if (cover.Tri >= 0)
            {
                ref var c = ref tri[cover.Tri]; var keep = t1; double margin = 0;
                for (var i = p0; i < p1;)
                {
                    ref var p = ref _parts[i]; ref var g = ref segments[p.Segment];
                    if (e.Behind(c, g, p)) { Hide(p.Segment, p.T0, p.T1); p = _parts[--p1]; } else { margin = Math.Max(margin, e.Allowance(c, g)); i++; }
                }
                if (p0 == p1) return;
                for (var i = t1; i < n; i++) if (_tris[i] == cover.Tri || !e.Under(tri[_tris[i]], c, box, margin)) _tris[keep++] = _tris[i];
                n = keep;
            }
            int count = p1 - p0, faces = n - t1; double w = x1 - x0, h = y1 - y0;
            // Lines on top of each other, or on the sides of triangles, never come apart. Cutting them further only repeats the same work.
            var pairs = (long)count * faces; idle = pairs > before / 4 * 3 ? idle + 1 : 0;
            if (count <= 3 || faces <= 8 || idle >= 2 || depth > 48 || Math.Max(w, h) < e._eps * 64)
            {
                for (var i = p0; i < p1; i++) Leaf(_parts[i], t1, n);
                return;
            }
            var byX = w >= h; var line = byX ? (x0 + x1) / 2 : (y0 + y1) / 2;
            for (var half = 0; half < 2; half++)
            {
                Room(ref _parts, checked(p1 + count)); var q = p1;
                for (var i = p0; i < p1; i++)
                {
                    var p = _parts[i]; ref var g = ref segments[p.Segment];
                    if (byX) Keep(ref p, g.X, g.Dx, line, half == 1); else Keep(ref p, g.Y, g.Dy, line, half == 1);
                    if (p.T0 < p.T1 || p.T0 == p.T1 && _parts[i].T0 == _parts[i].T1) _parts[q++] = p;
                }
                if (q > p1) Node(t1, n, p1, q, depth + 1, pairs, idle);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Leaf(in Part part, int t0, int t1)
        {
            ref var g = ref e._segments[part.Segment]; var tri = e._tri;
            double lo = part.T0, hi = part.T1, length = Math.Sqrt(g.Dx * g.Dx + g.Dy * g.Dy + g.Dz * g.Dz), reach = length > 0 ? e._reach / length : 0; _inside.Clear(); _own.Clear();
            for (var i = t0; i < t1; i++)
            {
                if ((i - t0 & 0xFFFF) == 0) e._token.ThrowIfCancellationRequested();
                ref var f = ref tri[_tris[i]];
                double a = part.T0, b = part.T1, gap = f.A * g.X + f.B * g.Y + f.C - g.Z, d = f.A * g.Dx + f.B * g.Dy - g.Dz;
                // The angle of a facet is not the angle of the curved face it stands for, so an own face keeps the whole tolerance.
                var own = Own(f, g); var least = Math.Max(f.Least, own ? e._tolerance : e._tolerance - Math.Abs(d) * reach);
                if (!Over(f, g, gap, d, least, ref a, ref b)) continue;
                if (own && g.Aside > 0) { Note(0, a, b); continue; }
                if (own ? HideOwn(e._source[_tris[i]], g, gap, d, Math.Max(least, g.OwnError * f.Slope), a, b, ref lo, ref hi) : Hide(a, b, ref lo, ref hi)) { Hide(part.Segment, part.T0, part.T1); return; }
            }
            if (lo > part.T0) Hide(part.Segment, part.T0, lo);
            if (hi < part.T1) Hide(part.Segment, hi, part.T1);
            foreach (var (a, b) in _inside) if (b > lo && a < hi) Hide(part.Segment, a, b);
            if (_own.Count > 0) HideOutline(part, t0, t1);
        }
        /// <summary>The part of a..b where the triangle lies over the line and more than least in front.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Over(in Tri f, in Segment g, double gap, double d, double least, ref double a, ref double b) =>
            Math.Max(gap + d * a, gap + d * b) > least && Cut(gap - least, d, ref a, ref b)
                && Cut(f.Ax * g.X + f.Ay * g.Y + f.Ac, f.Ax * g.Dx + f.Ay * g.Dy, ref a, ref b)
                && Cut(f.Bx * g.X + f.By * g.Y + f.Bc, f.Bx * g.Dx + f.By * g.Dy, ref a, ref b)
                && Cut(f.Cx * g.X + f.Cy * g.Y + f.Cc, f.Cx * g.Dx + f.Cy * g.Dy, ref a, ref b)
                // The widened sides of a sharp corner meet far beyond it.
                && Cut(g.X - f.X0, g.Dx, ref a, ref b) && Cut(f.X1 - g.X, -g.Dx, ref a, ref b)
                && Cut(g.Y - f.Y0, g.Dy, ref a, ref b) && Cut(f.Y1 - g.Y, -g.Dy, ref a, ref b);
        /// <summary>Takes a stretch out of lo..hi. True when nothing is left.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Hide(double a, double b, ref double lo, ref double hi)
        {
            if (a == b && lo < hi) return false;
            if (a <= lo) { if (b >= hi) return true; lo = Math.Max(lo, b); }
            else if (b >= hi) hi = Math.Min(hi, a);
            else _inside.Add((a, b));
            return false;
        }
        /// <summary>
        /// An own facet hides an edge only where the edge is further from the facet's plane than its error, or deeper than its lowest corner.
        /// Without the corner, a facet near an outline, which is steep, would let lines far below it show. The outline itself: see HideOutline.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool HideOwn(in Triangle t, in Segment g, double gap, double d, double least, double a, double b, ref double lo, ref double hi)
        {
            double u = a, v = b;
            return Cut(gap - least, d, ref u, ref v) && Hide(u, v, ref lo, ref hi)
                || Cut(Math.Min(t.A.Z, Math.Min(t.B.Z, t.C.Z)) - g.OwnError - g.Z, -g.Dz, ref a, ref b) && Hide(a, b, ref lo, ref hi);
        }
        private void Note(int place, double a, double b) { if (a < b) { _own.Add((a, place, 1)); _own.Add((b, place, -1)); } }
        /// <summary>
        /// Next to an outline its own face lies on one side only, but a facet there can reach over the line and end well above it. So its own
        /// face hides it only where it is in front of the line and of both its sides, just further out than such a facet can reach.
        /// Nothing about the facet itself tells the two apart: on a slope, one that is far in front can have its plane and its lowest corner near the line.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void HideOutline(in Part part, int t0, int t1)
        {
            for (var side = 1; side <= 2; side++)
            {
                var g = e._segments[part.Segment]; double step = side == 1 ? g.Aside : -g.Aside; g.X -= g.Dy * step; g.Y += g.Dx * step;
                for (var i = t0; i < t1; i++)
                {
                    if ((i - t0 & 0xFFFF) == 0) e._token.ThrowIfCancellationRequested();
                    ref var f = ref e._tri[_tris[i]]; if (!Own(f, g)) continue;
                    double a = part.T0, b = part.T1;
                    if (Over(f, g, f.A * g.X + f.B * g.Y + f.C - g.Z, f.A * g.Dx + f.B * g.Dy - g.Dz, Math.Max(f.Least, e._tolerance), ref a, ref b)) Note(side, a, b);
                }
            }
            _own.Sort(); Span<int> count = stackalloc int[3]; count.Clear(); double from = 0; var hidden = false;
            foreach (var (at, place, change) in _own)
            {
                count[place] += change; var all = count[0] > 0 && count[1] > 0 && count[2] > 0;
                if (all && !hidden) from = at; else if (hidden && !all) Hide(part.Segment, from, at);
                hidden = all;
            }
        }
        /// <summary>Keeps the part of a..b where value + t * slope is not negative.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Cut(double value, double slope, ref double a, ref double b)
        {
            if (slope == 0) return value >= 0;
            var t = -value / slope;
            if (slope > 0) { if (t > a) a = t; } else if (t < b) b = t;
            return a <= b;
        }
    }
}
