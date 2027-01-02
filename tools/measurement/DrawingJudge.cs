using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Placement;

namespace M2DPlus.Measurements;

/// <summary>
/// Judges a drawing by what is seen. At any place it finds the nearest surface by looking at every triangle there, which shares nothing with the
/// way drawings are made. So there has to be a line wherever something changes, and something has to change under every line.
///
/// Linked into the Core tests and worker-bench, never shipped in the plug-in.
/// </summary>
internal sealed class DrawingJudge
{
    internal enum Kind { Cut, Visible, Hidden, Undecided }

    /// <param name="Points">x, y, z in the view.</param>
    /// <param name="Object">What it belongs to.</param>
    /// <param name="Free">A curve of its own, or a line of glass. Nothing has to change under it.</param>
    internal sealed record Line(double[] Points, Kind Kind, int Object, bool Free = false);

    /// <summary>What lies between two places beside each other.</summary>
    internal enum Change
    {
        None,
        /// <summary>The cut begins.</summary>
        Cut,
        /// <summary>From one thing that is cut to another.</summary>
        Inside,
        /// <summary>From one height to another, or to nothing at all.</summary>
        Step,
        /// <summary>A round face hides a part of itself.</summary>
        Fold,
        /// <summary>Two faces of one thing meet at an angle.</summary>
        Crease,
        /// <summary>The same at so small an angle that it may count as smooth.</summary>
        Shallow,
        Smooth,
        /// <summary>One thing ends in the face of another.</summary>
        Flush,
        /// <summary>One thing runs into another at an angle. No edge of either lies there.</summary>
        Meet,
        /// <summary>The far plane ends what is seen.</summary>
        Back
    }

    /// <summary>Lengths in the units of the model.</summary>
    internal sealed class Verdict
    {
        /// <summary>How much of each change there is, and how much of it has no line.</summary>
        internal SortedDictionary<Change, (double All, double Missing)> Changes { get; } = [];
        /// <summary>How much of the lines of each kind runs over each change. Free curves are left out, and sheets that are seen from their edge.</summary>
        internal SortedDictionary<(Kind Kind, Change Change), double> Under { get; } = [];
        /// <summary>Lines that lie on another one.</summary>
        internal double Doubled { get; set; }
        /// <summary>Visible lines with something above them, here and on both sides.</summary>
        internal double Covered { get; set; }
        /// <summary>Hidden lines with nothing above them, here and on both sides.</summary>
        internal double Bare { get; set; }
        internal double Needed => Changes.Where(c => Needs(c.Key)).Sum(c => c.Value.All);
        internal double Missing => Changes.Where(c => Needs(c.Key)).Sum(c => c.Value.Missing);
        internal double Visible => Under.Where(u => u.Key.Kind == Kind.Visible).Sum(u => u.Value);
        internal double Wrong => Under.Where(u => u.Key.Kind == Kind.Visible && u.Key.Change is Change.None or Change.Smooth or Change.Inside).Sum(u => u.Value);
        /// <summary>Where the faults are, the longest first.</summary>
        internal List<(double Length, string What, string Of, double X, double Y)> Faults { get; } = [];

        private static bool Needs(Change c) => c is Change.Cut or Change.Inside or Change.Step or Change.Fold or Change.Crease;
        public override string ToString() => FormattableString.Invariant($"{Missing:F1} of {Needed:F0} has no line, {Wrong:F1} of {Visible:F0} has nothing under it, {Covered:F1} visible under something, {Bare:F1} hidden under nothing, {Doubled:F1} drawn twice") +
            string.Concat(Faults.GroupBy(f => f.What).SelectMany(f => f.Take(3)).Select(f => FormattableString.Invariant($"\n  {f.What}: {f.Length:F1} of {f.Of} around {f.X:F1}, {f.Y:F1}")));
    }

    /// <param name="Object">-1 where nothing is seen.</param>
    /// <param name="Face">-1 inside something that is cut.</param>
    private readonly record struct Spot(int Object, int Face, double Z, int Triangle) { internal bool Solid => Object >= 0 && Face < 0; }

    private readonly double[] _corners; // three corners of x, y, z per triangle
    private readonly int[] _object, _face, _start, _items;
    /// <summary>By triangle whether it is the surface of material that the plane may cut, and by object whether the plane leaves it alone.</summary>
    private readonly bool[] _solid, _whole;
    /// <summary>By triangle how high it may be and stay. What lies in the plane stays.</summary>
    private readonly double[] _top;
    private readonly double _cut, _far, _x0, _y0, _x1, _y1, _cell, _aside, _tolerance, _slack;
    private readonly int _nx, _ny;
    /// <summary>The crop ends the view on this side, so the outer edge of what is seen there is no line.</summary>
    private readonly bool _cropX0, _cropY0, _cropX1, _cropY1;

    /// <param name="objects">With a finer mesh than the one that is judged.</param>
    /// <param name="aside">How far to the left and right of a line the two places are that it is judged by.</param>
    internal DrawingJudge(IReadOnlyList<PlacedShape> objects, DrawnView view, double aside)
    {
        _cut = view.Cut + view.Tolerance; _far = view.Far - view.Tolerance; _aside = aside; _tolerance = view.Tolerance; _slack = view.Tolerance + view.Mesh; _whole = [.. objects.Select(o => o.Whole)];
        var found = new (double[] Corners, List<int> Faces, List<double> Top, List<bool> Solid)[objects.Count];
        Parallel.For(0, found.Length, o =>
        {
            var shape = objects[o].Shape; var to = view.Turn.After(objects[o].Place); var p = shape.Points; var q = new double[p.Length]; var corners = new double[9 * shape.Triangles]; var faces = new List<int>(); var top = new List<double>(); var solid = new List<bool>();
            for (var i = 0; i < p.Length; i += 3)
            {
                q[i] = to.Xx * p[i] + to.Xy * p[i + 1] + to.Xz * p[i + 2] + to.X; q[i + 1] = to.Yx * p[i] + to.Yy * p[i + 1] + to.Yz * p[i + 2] + to.Y;
                q[i + 2] = to.Zx * p[i] + to.Zy * p[i + 1] + to.Zz * p[i + 2] + to.Z;
            }
            bool InPlane(int from, int count) { for (var c = 3 * from; c < 3 * (from + count); c++) if (!(Math.Abs(q[3 * shape.Corners[c] + 2] - view.Cut) <= _tolerance)) return false; return true; }
            var flat = shape.IsMesh ? null : Array.ConvertAll(shape.Faces, f => InPlane(f.First, f.Count));
            // What only stands on the plane is not cut.
            var cut = new bool[shape.Solid.Length]; for (var c = 0; c < shape.Corners.Length; c++) if (q[3 * shape.Corners[c] + 2] < view.Cut - _tolerance) cut[shape.PartOf[shape.FaceOf[c / 3]]] = !_whole[o];
            // Glass hides nothing. Nothing is seen of it but its lines.
            for (var t = 0; t < shape.Triangles && !objects[o].Clear; t++)
            {
                int a = 3 * shape.Corners[3 * t], b = 3 * shape.Corners[3 * t + 1], c = 3 * shape.Corners[3 * t + 2];
                if (Most(q[a], q[b], q[c]) < view.X0 || Least(q[a], q[b], q[c]) > view.X1 || Most(q[a + 1], q[b + 1], q[c + 1]) < view.Y0 || Least(q[a + 1], q[b + 1], q[c + 1]) > view.Y1) continue;
                var at = corners.AsSpan(9 * faces.Count, 9); q.AsSpan(a, 3).CopyTo(at); q.AsSpan(b, 3).CopyTo(at[3..]); q.AsSpan(c, 3).CopyTo(at[6..]); faces.Add(shape.FaceOf[t]);
                top.Add(_whole[o] ? double.PositiveInfinity : flat?[shape.FaceOf[t]] ?? InPlane(t, 1) ? _cut : view.Cut); var part = shape.PartOf[shape.FaceOf[t]]; solid.Add(cut[part] && shape.Solid[part]);
            }
            found[o] = (corners[..(9 * faces.Count)], faces, top, solid);
        });
        _corners = [.. found.SelectMany(f => f.Corners)]; _face = [.. found.SelectMany(f => f.Faces)]; _top = [.. found.SelectMany(f => f.Top)]; _solid = [.. found.SelectMany(f => f.Solid)]; _object = [.. found.SelectMany((f, o) => Enumerable.Repeat(o, f.Faces.Count))];
        double x0 = double.MaxValue, y0 = x0, x1 = double.MinValue, y1 = x1;
        for (var i = 0; i < _corners.Length; i += 3) { x0 = Math.Min(x0, _corners[i]); x1 = Math.Max(x1, _corners[i]); y0 = Math.Min(y0, _corners[i + 1]); y1 = Math.Max(y1, _corners[i + 1]); }
        (_cropX0, _cropX1, _cropY0, _cropY1) = (x0 < view.X0 - 1e-6, x1 > view.X1 + 1e-6, y0 < view.Y0 - 1e-6, y1 > view.Y1 + 1e-6);
        (_x0, _x1, _y0, _y1) = (Math.Max(x0, view.X0), Math.Min(x1, view.X1), Math.Max(y0, view.Y0), Math.Min(y1, view.Y1));
        // The triangles by the cells of a grid they lie in.
        _cell = Math.Max(1e-9, Math.Sqrt((_x1 - _x0) * (_y1 - _y0) / Math.Clamp(2L * _object.Length, 1000, 4_000_000))); _nx = (int)((_x1 - _x0) / _cell) + 1; _ny = (int)((_y1 - _y0) / _cell) + 1;
        _start = new int[_nx * _ny + 1]; _items = [];
        for (var i = 0; i < _object.Length; i++) Cells(i, c => _start[c + 1]++);
        for (var c = 0; c < _nx * _ny; c++) _start[c + 1] += _start[c];
        _items = new int[_start[^1]]; var next = (int[])_start.Clone(); for (var i = 0; i < _object.Length; i++) Cells(i, c => _items[next[c]++] = i);
    }
    private static double Least(double a, double b, double c) => Math.Min(a, Math.Min(b, c));
    private static double Most(double a, double b, double c) => Math.Max(a, Math.Max(b, c));

    private void Cells(int triangle, Action<int> found)
    {
        var p = _corners.AsSpan(9 * triangle, 9); double ly = Least(p[1], p[4], p[7]), hy = Most(p[1], p[4], p[7]); int j0 = Math.Max(0, (int)Math.Floor((ly - _y0) / _cell)), j1 = Math.Min(_ny - 1, (int)Math.Floor((hy - _y0) / _cell));
        for (var j = j0; j <= j1; j++)
        {
            // How far the triangle reaches left and right within this row.
            double a = _y0 + j * _cell - 1e-6 * _cell, b = a + _cell * (1 + 2e-6), lx = double.MaxValue, hx = double.MinValue;
            for (var k = 0; k < 9; k += 3)
            {
                double x0 = p[k], y0 = p[k + 1], x1 = p[(k + 3) % 9], y1 = p[(k + 3) % 9 + 1]; if (Math.Max(y0, y1) < a || Math.Min(y0, y1) > b) continue;
                double t0 = 0, t1 = 1; if (y0 != y1) { double ta = (a - y0) / (y1 - y0), tb = (b - y0) / (y1 - y0); t0 = Math.Clamp(Math.Min(ta, tb), 0, 1); t1 = Math.Clamp(Math.Max(ta, tb), 0, 1); }
                double u = x0 + t0 * (x1 - x0), v = x0 + t1 * (x1 - x0); lx = Math.Min(lx, Math.Min(u, v)); hx = Math.Max(hx, Math.Max(u, v));
            }
            if (lx > hx) continue;
            int i0 = Math.Max(0, (int)Math.Floor((lx - _x0) / _cell - 1e-6)), i1 = Math.Min(_nx - 1, (int)Math.Floor((hx - _x0) / _cell + 1e-6));
            for (var i = i0; i <= i1; i++) found(j * _nx + i);
        }
    }

    /// <summary>What is seen at a place.</summary>
    private Spot At(double x, double y)
    {
        var best = new Spot(-1, -1, double.MinValue, -1); int i = (int)Math.Floor((x - _x0) / _cell), j = (int)Math.Floor((y - _y0) / _cell); if (i < 0 || j < 0 || i >= _nx || j >= _ny) return best;
        Span<int> odd = stackalloc int[32]; var n = 0; var c = j * _nx + i;
        for (var k = _start[c]; k < _start[c + 1]; k++)
        {
            var t = _items[k]; if (Height(t, x, y) is not { } z) continue;
            var o = _object[t]; if (z <= _top[t]) { if (z > best.Z && (z >= _far || _whole[o])) best = new(o, _face[t], z, t); continue; }
            // Under an odd number of its own faces a solid is cut here.
            if (!_solid[t]) continue; var at = odd[..n].IndexOf(o); if (at >= 0) odd[at] = odd[--n]; else if (n < odd.Length) odd[n++] = o;
        }
        if (n == 0 || best.Z > _cut) return best;
        var least = odd[0]; for (var k = 1; k < n; k++) least = Math.Min(least, odd[k]); return new(least, -1, _cut, -1);
    }

    /// <summary>The faces that lie in the same plane as the one that is seen: whether an edge of one of them runs between two places.</summary>
    private bool SameFaces(double x0, double y0, double x1, double y1)
    {
        HashSet<(int, int)> Top(double x, double y)
        {
            var found = new HashSet<(int, int)>(); var top = At(x, y).Z - _tolerance; int c = (int)Math.Floor((y - _y0) / _cell) * _nx + (int)Math.Floor((x - _x0) / _cell); if (x < _x0 || y < _y0 || x > _x1 || y > _y1) return found;
            for (var k = _start[c]; k < _start[c + 1]; k++) { var t = _items[k]; if (Height(t, x, y) is { } z && z >= top && z <= _top[t]) found.Add((_object[t], _face[t])); }
            return found;
        }
        return Top(x0, y0).SetEquals(Top(x1, y1));
    }

    private double? Height(int t, double x, double y)
    {
        var p = _corners.AsSpan(9 * t, 9); double ax = p[0] - x, ay = p[1] - y, bx = p[3] - x, by = p[4] - y, cx = p[6] - x, cy = p[7] - y, u = ax * by - ay * bx, v = bx * cy - by * cx, w = cx * ay - cy * ax;
        return u > 0 && v > 0 && w > 0 || u < 0 && v < 0 && w < 0 ? (v * p[2] + w * p[5] + u * p[8]) / (u + v + w) : null;
    }

    private Vector3 Facet(int t)
    {
        var p = _corners.AsSpan(9 * t, 9); var n = new Vector3(p[3] - p[0], p[4] - p[1], p[5] - p[2]).Cross(new(p[6] - p[0], p[7] - p[1], p[8] - p[2])); return n * ((n.Z < 0 ? -1 : 1) / n.Length);
    }

    /// <summary>What changes on the way from one place to another, and where: halves the way until both are as good as one place.</summary>
    private Change Between(double x0, double y0, ref Spot a, double x1, double y1, ref Spot b, out double x, out double y)
    {
        const double Angle = 3 * Math.PI / 180; var near = .2 * _aside; x = (x0 + x1) / 2; y = (y0 + y1) / 2;
        if (a.Object < 0 && b.Object < 0) return Change.None;
        if (a.Solid && b.Solid) return a.Object == b.Object ? Change.None : Change.Inside;
        bool Same(Spot p, Spot q) => p.Object == q.Object && p.Face == q.Face;
        if (Same(a, b) && Math.Abs(a.Z - b.Z) < 2 * near) return Change.None;
        for (var i = 0; i < 40 && Math.Abs(x1 - x0) + Math.Abs(y1 - y0) > 1e-4 * _aside; i++)
        {
            x = (x0 + x1) / 2; y = (y0 + y1) / 2; var middle = At(x, y);
            if (Same(a, b) && Same(a, middle) ? Math.Abs(middle.Z - a.Z) > Math.Abs(middle.Z - b.Z) : !Same(a, middle)) { x1 = x; y1 = y; b = middle; } else { x0 = x; y0 = y; a = middle; }
            if (Same(a, b) && Math.Abs(a.Z - b.Z) < near / 5) return Change.None;
        }
        var step = Math.Abs(a.Z - b.Z) > near;
        if (a.Solid || b.Solid) return a.Solid && b.Solid ? Change.Inside : !step && _whole[a.Solid ? b.Object : a.Object] ? Change.Meet : Change.Cut;
        var upper = a.Z > b.Z ? a : b; if (step && upper.Z < _far + 2 * _aside && !_whole[upper.Object]) return Change.Back;
        if (a.Object < 0 || b.Object < 0) return Change.Step;
        var turn = Math.Acos(Math.Clamp(Facet(a.Triangle).Dot(Facet(b.Triangle)), -1, 1));
        if (a.Object != b.Object) return step ? Change.Step : turn > Angle ? Change.Meet : Change.Flush;
        if (step) return a.Face == b.Face ? Change.Fold : Change.Step;
        return a.Face == b.Face ? Change.None : turn > Angle ? Change.Crease : turn > Angle / 6 ? Change.Shallow : Change.Smooth;
    }

    private static string Pair(int a, int b) => a == b ? $"{a}" : $"{Math.Min(a, b)} and {Math.Max(a, b)}";

    /// <param name="spacing">Between the rows along which changes are looked for.</param>
    /// <param name="within">A change needs a line this near.</param>
    internal Verdict Judge(IReadOnlyList<Line> lines, double spacing, double within)
    {
        var verdict = new Verdict(); if (_object.Length == 0) return verdict;
        var near = new Near(lines.Where(l => l.Kind is Kind.Cut or Kind.Visible), 20 * within); var all = new Near(lines, 20 * within); var gate = new object(); var faults = new Dictionary<(string What, string Of, int, int), (double Length, double X, double Y)>();
        void Fault(string what, string of, double length, double x, double y)
        {
            var key = (what, of, (int)Math.Floor(x / (20 * spacing)), (int)Math.Floor(y / (20 * spacing))); var (l, sx, sy) = faults.GetValueOrDefault(key); faults[key] = (l + length, sx + length * x, sy + length * y);
        }

        // Rows in both directions. A line crosses those of both together this often on average.
        var each = spacing * Math.PI / 4; var step = 2 * _aside;
        foreach (var across in new[] { false, true })
        {
            double a0 = across ? _y0 : _x0, a1 = across ? _y1 : _x1, b0 = across ? _x0 : _y0, b1 = across ? _x1 : _y1;
            if (!(across ? _cropX0 : _cropY0)) b0 -= 2 * step; if (!(across ? _cropX1 : _cropY1)) b1 += 2 * step;
            Parallel.For(0, (int)((a1 - a0) / spacing), row =>
            {
                var at = a0 + (row + .5137) * spacing; var before = default(Spot); var mine = new List<(Change What, double X, double Y, bool Missing, string Of)>();
                for (var k = 0; b0 + (k + .3719) * step < b1; k++)
                {
                    double along = b0 + (k + .3719) * step, x = across ? along : at, y = across ? at : along; var now = At(x, y);
                    Spot a = before, b = now;
                    if (k > 0 && Between(across ? x - step : x, across ? y : y - step, ref a, x, y, ref b, out var cx, out var cy) is var what and not Change.None) mine.Add((what, cx, cy, !near.Has(cx, cy, within), Pair(a.Object, b.Object)));
                    before = now;
                }
                lock (gate) foreach (var (what, x, y, missing, of) in mine)
                {
                    var (length, without) = verdict.Changes.GetValueOrDefault(what); verdict.Changes[what] = (length + each, without + (missing ? each : 0));
                    if (missing && what is not (Change.Shallow or Change.Smooth or Change.Flush or Change.Meet or Change.Back)) Fault($"no line at a {what}", of, each, x, y);
                }
            });
        }

        Parallel.ForEach(lines.Where(l => l.Kind != Kind.Undecided), line =>
        {
            var p = line.Points; var mine = new List<(Change What, double Length, double X, double Y, bool Above, bool Below, bool Alone, bool Twice, string Of)>();
            for (var i = 3; i < p.Length; i += 3)
            {
                double x0 = p[i - 3], y0 = p[i - 2], z0 = p[i - 1], dx = p[i] - x0, dy = p[i + 1] - y0, dz = p[i + 2] - z0, length = Math.Sqrt(dx * dx + dy * dy); if (!(length > 0)) continue;
                var parts = Math.Max(1, (int)Math.Ceiling(length / (10 * _aside)));
                for (var s = 0; s < parts; s++)
                {
                    double t = (s + .4871) / parts, x = x0 + t * dx, y = y0 + t * dy, z = z0 + t * dz, nx = -dy / length * _aside, ny = dx / length * _aside;
                    if (_cropX0 && x - _aside < _x0 || _cropX1 && x + _aside > _x1 || _cropY0 && y - _aside < _y0 || _cropY1 && y + _aside > _y1) continue;
                    Spot a = At(x - nx, y - ny), b = At(x + nx, y + ny), here = At(x, y), c = a, d = b;
                    var what = Between(x - nx, y - ny, ref c, x + nx, y + ny, ref d, out _, out _); if (what is Change.None or Change.Smooth && !a.Solid && (here.Object != line.Object && Math.Abs(here.Z - z) <= _tolerance || !SameFaces(x - nx, y - ny, x + nx, y + ny))) what = Change.Flush;
                    // Beside its own outline a round thing rises steeply, so there it does not count.
                    mine.Add((what, length / parts, x, y, here.Object != line.Object && Least(a.Z, b.Z, here.Z) > z + _slack, !a.Solid && !b.Solid && Most(a.Z, b.Z, here.Z) < z + _slack, what == Change.None && a.Object != line.Object && Math.Max(a.Z, b.Z) < z + _slack,
                        line.Kind != Kind.Cut && all.Runs(x, y, dx / length, dy / length, .1 * _aside, line), $"{line.Object}, where {Pair(a.Object, b.Object)} is seen"));
                }
            }
            lock (gate) foreach (var (what, length, x, y, above, below, alone, twice, of) in mine)
            {
                if (!line.Free && !alone) verdict.Under[(line.Kind, what)] = verdict.Under.GetValueOrDefault((line.Kind, what)) + length;
                if (line.Kind == Kind.Visible && !line.Free && !alone && what is Change.None or Change.Smooth or Change.Inside) Fault("nothing under a visible line", of, length, x, y);
                if (line.Kind == Kind.Visible && above) { verdict.Covered += length; Fault("a visible line lies lower", of, length, x, y); }
                if (twice) { verdict.Doubled += length; Fault("a line is drawn twice", of, length, x, y); }
                if (line.Kind == Kind.Hidden && below) { verdict.Bare += length; Fault("a hidden line lies on top", of, length, x, y); }
            }
        });
        verdict.Faults.AddRange(faults.Select(f => (f.Value.Length, f.Key.What, f.Key.Of, f.Value.X / f.Value.Length, f.Value.Y / f.Value.Length)).OrderByDescending(f => f.Length));
        return verdict;
    }

    /// <summary>The sides of lines by where they are.</summary>
    internal sealed class Near
    {
        private readonly double _cell; private readonly Dictionary<(int, int), List<(double X0, double Y0, double X1, double Y1, Line Line)>> _cells = [];
        internal Near(IEnumerable<Line> lines, double cell)
        {
            _cell = cell;
            foreach (var l in lines)
                for (var i = 3; i < l.Points.Length; i += 3)
                {
                    double x0 = l.Points[i - 3], y0 = l.Points[i - 2], x1 = l.Points[i], y1 = l.Points[i + 1]; var steps = (int)Math.Ceiling(Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0)) / (cell / 2)); (int, int)? last = null;
                    for (var s = 0; s <= steps; s++)
                    {
                        var t = steps == 0 ? 0 : (double)s / steps; var key = ((int)Math.Floor((x0 + t * (x1 - x0)) / cell), (int)Math.Floor((y0 + t * (y1 - y0)) / cell)); if (key == last) continue;
                        last = key; if (!_cells.TryGetValue(key, out var list)) _cells.Add(key, list = []); list.Add((x0, y0, x1, y1, l));
                    }
                }
        }

        internal bool Has(double x, double y, double within) => Any(x, y, within, (_, _, _) => true);
        /// <summary>Whether another line runs here in the same direction.</summary>
        internal bool Runs(double x, double y, double ux, double uy, double within, Line except) => Any(x, y, within, (dx, dy, l) => l != except && Math.Abs(dx * uy - dy * ux) < .02 * Math.Sqrt(dx * dx + dy * dy));

        private bool Any(double x, double y, double within, Func<double, double, Line, bool> wanted)
        {
            int cx = (int)Math.Floor(x / _cell), cy = (int)Math.Floor(y / _cell);
            for (var i = cx - 1; i <= cx + 1; i++) for (var j = cy - 1; j <= cy + 1; j++)
                if (_cells.TryGetValue((i, j), out var list)) foreach (var (x0, y0, x1, y1, line) in list)
                {
                    double dx = x1 - x0, dy = y1 - y0, l = dx * dx + dy * dy, t = l > 0 ? Math.Clamp(((x - x0) * dx + (y - y0) * dy) / l, 0, 1) : 0, ex = x0 + t * dx - x, ey = y0 + t * dy - y;
                    if (ex * ex + ey * ey <= within * within && wanted(dx, dy, line)) return true;
                }
            return false;
        }
    }
}
