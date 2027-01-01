using System.Numerics;
using System.Runtime.CompilerServices;
using Triangle = M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer.Triangle;
using V = System.Numerics.Vector<double>;

namespace M2DPlus.Core.Experimental.IntervalVisibility;

// The triangles over the drawing, under a tree of boxes. Where a triangle stands in it decides how long a search takes, never what it finds.
public sealed partial class IntervalEngine
{
    /// <summary>As many triangles as a vector holds numbers, four on most processors. One instruction does the same for all of them.</summary>
    private struct Group
    {
        // Three sides as signed distances (positive inside), then the plane z = A x + B y + C.
        public V Ax, Ay, Ac, Bx, By, Bc, Cx, Cy, Cc, A, B, C, X0, X1, Y0, Y1, Z0, Z1;
        /// <summary>Vertical distance that means nothing on this slope.</summary>
        public V Least;
        public V Face;
    }
    /// <summary>The boxes of as many groups or nodes: number First and those after it. Nodes are numbered on from the groups, the top one last.</summary>
    private struct Node { public V X0, X1, Y0, Y1, Z1; public int First; }

    private const ulong Outside = ulong.MaxValue; // the key of a triangle that is not over the drawing
    private Group[] _groups = [];
    private Node[] _nodes = [];

    /// <summary>Returns the size of the tree.</summary>
    private long BuildTree()
    {
        var bits = 32 - BitOperations.LeadingZeroCount((uint)_source.Length); // of the index of a triangle
        var order = Order(bits);
        static int Above(int count) => (count + V.Count - 1) / V.Count;
        int groups = Above(order.Length), nodes = 0; for (var n = groups; n > 1; nodes += n) n = Above(n);
        Charge(groups, Unsafe.SizeOf<Group>()); Charge(nodes, Unsafe.SizeOf<Node>());
        _groups = GC.AllocateUninitializedArray<Group>(groups); _nodes = GC.AllocateUninitializedArray<Node>(nodes);
        Each(groups, i => Fill(i, order, bits));
        for (int from = 0, to = groups; to - from > 1;)
        {
            int first = from, last = to;
            Each(Above(last - first), i => Fill(ref _nodes[last - groups + i], first + i * V.Count, last));
            (from, to) = (to, to + Above(to - from));
        }
        Release(order.Length * (long)sizeof(ulong)); // it ends here
        return groups * (long)Unsafe.SizeOf<Group>() + nodes * (long)Unsafe.SizeOf<Node>();
    }

    /// <summary>A few hundred at a time on each thread. Fewer than that are done before another thread has started.</summary>
    private void Each(int count, Action<int> what)
    {
        const int share = 256;
        if (count <= share) for (var i = 0; i < count; i++) what(i);
        else Parallel.For(0, (count + share - 1) / share, _options, s => { for (int i = s * share, end = Math.Min(count, i + share); i < end; i++) what(i); });
    }

    /// <summary>
    /// The triangles over the drawing, each as its index in the last bits. Large and small ones are kept apart, in steps of four, or a few large
    /// boxes would make every node large. The largest come last, which is where a search begins: they hide the most. Those of one size
    /// follow a curve that stays near a place before it moves on (the bits of X and Y in turn).
    /// </summary>
    private ulong[] Order(int bits)
    {
        const int parts = 1024, chunk = 8192; var chunks = (_source.Length + chunk - 1) / chunk; var scratch = _source.Length * (long)sizeof(ulong) + chunks * parts * sizeof(int);
        Charge(scratch); var keys = GC.AllocateUninitializedArray<ulong>(_source.Length); var at = new int[chunks * parts];
        ReadOnlySpan<ulong> Of(int c) => keys.AsSpan(c * chunk, Math.Min(chunk, keys.Length - c * chunk));
        static int Part(ulong key) => (int)(key >> 54);
        Each(keys.Length, i => keys[i] = Key(_source[i], i, bits));
        // Two steps that threads can share: into parts by the leading bits, then each part is sorted.
        Parallel.For(0, chunks, _options, c => { var count = at.AsSpan(c * parts, parts); foreach (var key in Of(c)) if (key != Outside) count[Part(key)]++; });
        var start = new int[parts + 1]; var total = 0;
        for (var p = 0; p < parts; p++)
        {
            start[p] = total;
            for (var i = p; i < at.Length; i += parts) (at[i], total) = (total, total + at[i]);
        }
        start[parts] = total;
        Charge(total, sizeof(ulong)); var order = GC.AllocateUninitializedArray<ulong>(total);
        Parallel.For(0, chunks, _options, c => { foreach (var key in Of(c)) if (key != Outside) order[at[c * parts + Part(key)]++] = key; });
        Parallel.For(0, parts, _options, p => order.AsSpan(start[p]..start[p + 1]).Sort());
        Release(scratch); return order;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private ulong Key(in Triangle t, int index, int bits)
    {
        double x0 = Math.Min(t.A.X, Math.Min(t.B.X, t.C.X)) - _ox, x1 = Math.Max(t.A.X, Math.Max(t.B.X, t.C.X)) - _ox;
        double y0 = Math.Min(t.A.Y, Math.Min(t.B.Y, t.C.Y)) - _oy, y1 = Math.Max(t.A.Y, Math.Max(t.B.Y, t.C.Y)) - _oy;
        if (!(x1 >= _x0 && x0 <= _x1 && y1 >= _y0 && y0 <= _y1)) return Outside;
        x0 = Math.Max(x0, _x0); x1 = Math.Min(x1, _x1); y0 = Math.Max(y0, _y0); y1 = Math.Min(y1, _y1); // what lies over the drawing
        var axis = (61 - bits) / 2; double wide = _x1 - _x0, high = _y1 - _y0, most = (1L << axis) - 1;
        var size = (ulong)(15 - Math.Min(15, Math.ILogB(Math.Max(wide, high) / Math.Max(Math.Max(x1 - x0, y1 - y0), _eps)))) / 2;
        ulong x = (ulong)(((x0 + x1) / 2 - _x0) / wide * most), y = (ulong)(((y0 + y1) / 2 - _y0) / high * most);
        return size << 61 | (Spread(x) | Spread(y) << 1) << bits | (uint)index;
        // Puts a 0 before every bit.
        static ulong Spread(ulong v)
        {
            v = (v | v << 16) & 0x0000FFFF0000FFFF; v = (v | v << 8) & 0x00FF00FF00FF00FF; v = (v | v << 4) & 0x0F0F0F0F0F0F0F0F;
            v = (v | v << 2) & 0x3333333333333333; return (v | v << 1) & 0x5555555555555555;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref double At(ref V field, int lane) => ref Unsafe.Add(ref Unsafe.As<V, double>(ref field), lane);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Fill(int index, ulong[] order, int bits)
    {
        ref var group = ref _groups[index]; V none = new(double.PositiveInfinity);
        group.X0 = group.Y0 = none; group.X1 = group.Y1 = group.Z1 = -none; // a lane without a triangle touches nothing
        for (int lane = 0, i = index * V.Count; lane < V.Count && i < order.Length; lane++, i++) Prepare(_source[(int)(order[i] & (1UL << bits) - 1)], ref group, lane);
    }

    private void Prepare(in Triangle t, ref Group f, int lane)
    {
        double ax = t.A.X - _ox, ay = t.A.Y - _oy, bx = t.B.X - _ox, by = t.B.Y - _oy, cx = t.C.X - _ox, cy = t.C.Y - _oy;
        double ux = bx - ax, uy = by - ay, uz = t.B.Z - t.A.Z, vx = cx - ax, vy = cy - ay, vz = t.C.Z - t.A.Z, wx = cx - bx, wy = cy - by;
        var nz = ux * vy - uy * vx;
        double la = Math.Sqrt(ux * ux + uy * uy), lb = Math.Sqrt(wx * wx + wy * wy), lc = Math.Sqrt(vx * vx + vy * vy);
        // Edge-on to the view: narrower than the rounding allowance, it covers nothing its neighbours do not.
        if (!(Math.Abs(nz) > _eps * Math.Max(la, Math.Max(lb, lc))) || !(Math.Min(la, Math.Min(lb, lc)) > 0)) return;
        double sign = Math.Sign(nz), a = -(uy * vz - uz * vy) / nz, b = -(uz * vx - ux * vz) / nz, c = t.A.Z - a * ax - b * ay;
        if (!double.IsFinite(a + b + c)) return;
        Side(ref f.Ax, ref f.Ay, ref f.Ac, ax, ay, ux, uy, la * sign);
        Side(ref f.Bx, ref f.By, ref f.Bc, bx, by, wx, wy, lb * sign);
        Side(ref f.Cx, ref f.Cy, ref f.Cc, cx, cy, -vx, -vy, lc * sign);
        At(ref f.A, lane) = a; At(ref f.B, lane) = b; At(ref f.C, lane) = c; At(ref f.Face, lane) = t.Face < 0 ? -2 : t.Face;
        // On a steep face a tiny sideways error is a large depth, so rounding alone must not hide anything there.
        At(ref f.Least, lane) = Math.Max(_eps * Math.Sqrt(1 + a * a + b * b) * 2, _tolerance * 1e-3);
        At(ref f.X0, lane) = Math.Min(ax, Math.Min(bx, cx)) - _eps; At(ref f.X1, lane) = Math.Max(ax, Math.Max(bx, cx)) + _eps;
        At(ref f.Y0, lane) = Math.Min(ay, Math.Min(by, cy)) - _eps; At(ref f.Y1, lane) = Math.Max(ay, Math.Max(by, cy)) + _eps;
        At(ref f.Z0, lane) = Math.Min(t.A.Z, Math.Min(t.B.Z, t.C.Z)); At(ref f.Z1, lane) = Math.Max(t.A.Z, Math.Max(t.B.Z, t.C.Z));
        // Moved out by the rounding allowance, so triangles that share a side overlap instead of leaving a hairline.
        void Side(ref V x, ref V y, ref V c, double px, double py, double dx, double dy, double l)
        { double nx = -dy / l, ny = dx / l; At(ref x, lane) = nx; At(ref y, lane) = ny; At(ref c, lane) = _eps - (nx * px + ny * py); }
    }

    /// <summary>The boxes of what comes from first on, before last.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Fill(ref Node node, int first, int last)
    {
        V none = new(double.PositiveInfinity); node.First = first; node.X0 = node.Y0 = none; node.X1 = node.Y1 = node.Z1 = -none;
        for (int lane = 0, i = first; lane < V.Count && i < last; lane++, i++)
            if (i < _groups.Length) { ref var g = ref _groups[i]; Set(ref node, lane, g.X0, g.X1, g.Y0, g.Y1, g.Z1); }
            else { ref var n = ref _nodes[i - _groups.Length]; Set(ref node, lane, n.X0, n.X1, n.Y0, n.Y1, n.Z1); }
        static void Set(ref Node n, int lane, V x0, V x1, V y0, V y1, V z1)
        {
            double a = x0[0], b = x1[0], c = y0[0], d = y1[0], e = z1[0];
            for (var i = 1; i < V.Count; i++) { a = Math.Min(a, x0[i]); b = Math.Max(b, x1[i]); c = Math.Min(c, y0[i]); d = Math.Max(d, y1[i]); e = Math.Max(e, z1[i]); }
            At(ref n.X0, lane) = a; At(ref n.X1, lane) = b; At(ref n.Y0, lane) = c; At(ref n.Y1, lane) = d; At(ref n.Z1, lane) = e;
        }
    }
}
