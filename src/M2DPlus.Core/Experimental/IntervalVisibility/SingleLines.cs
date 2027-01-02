namespace M2DPlus.Core.Experimental.IntervalVisibility;

/// <summary>A part of a line, as fractions of its length in space.</summary>
public readonly record struct Stretch(double From, double To, bool Visible);

/// <summary>
/// Draws what lies on another line only once. Two things that touch share an edge, and things in a row show the same outline. A cut line
/// stays, then a visible one goes before a hidden one, then the nearer line, then the longer one. Where a line lies on itself, like a ring seen from
/// its side, the nearer part stays.
///
/// Whether a place on a line stays depends only on the lines at that place. So a drawing where one thing moved is as it would be from scratch.
/// Lines are taken side by side, and only sides at the same place need a look. Straight ones also have to run in the same direction, as far as one can
/// tell: short ones may turn more before one end leaves the other line. The sides of a round line are only near the true one, so they may turn by what
/// it bends. A round line only lies on another round one: a straight line that touches a circle does not open it.
/// </summary>
internal static class SingleLines
{
    /// <summary>Straight sides that differ by less than this in direction can always lie on each other, and by more than the other one never, in radians.</summary>
    private const double Turn = 1e-4, Most = .01;

    /// <param name="Round">Its sides stand for a bent curve. Those of any other line are straight themselves.</param>
    /// <param name="Order">Which goes first when nothing else tells them apart.</param>
    internal sealed record Line(Stroke Stroke, bool Round, long Order) { internal Stretch[] Stretches = []; }

    /// <param name="X">Where it starts, from the middle of the drawing.</param>
    /// <param name="Z">Its height in the middle.</param>
    /// <param name="Length">Of the part that is drawn.</param>
    /// <param name="Whole">Of all of it. What is hidden elsewhere must not matter.</param>
    /// <param name="From">Its start as a fraction of its line.</param>
    /// <param name="Rank">2 when cut, 1 when visible, 0 when hidden.</param>
    /// <param name="Bend">How much a round line turns from this side to the next, in radians. 0 for a straight one.</param>
    private readonly record struct Side(double X, double Y, double Z, double Dx, double Dy, double Length, double Whole, double From, double To, int Line, int Rank, double Bend)
    {
        internal bool Round => Bend > 0;
        internal double Left => Math.Min(X, X + Dx * Length);
        internal double Right => Math.Max(X, X + Dx * Length);
        internal double Low => Math.Min(Y, Y + Dy * Length);
        internal double High => Math.Max(Y, Y + Dy * Length);
    }

    /// <summary>How much a round line through a, b, c and d turns at b or c. 0 when it is straight from b to c: an arc that turns as much would lie
    /// too far from so long a side. Seen from the side a round line turns back on itself, and is straight too.</summary>
    /// <param name="distance">How far a line may lie from what it stands for.</param>
    internal static double Bend((double X, double Y)? a, (double X, double Y) b, (double X, double Y) c, (double X, double Y)? d, double distance)
    {
        double x = c.X - b.X, y = c.Y - b.Y, most = Math.Min(Math.PI / 2, 12 * distance / Math.Sqrt(x * x + y * y));
        return Math.Max(At(a is { } p ? (b.X - p.X, b.Y - p.Y) : null), At(d is { } q ? (q.X - c.X, q.Y - c.Y) : null));
        double At((double X, double Y)? beside) => beside is var (u, v) && Math.Abs(Math.Atan2(x * v - y * u, x * u + y * v)) is > Turn and var turn && turn <= most ? turn : 0;
    }

    /// <summary>Takes from each line what lies on another one.</summary>
    /// <param name="cuts">x, y at both ends of each side of the cut, and how much a round one turns there.</param>
    /// <param name="distance">Lines this close together are one line.</param>
    internal static void Remove(Line[] lines, IReadOnlyList<(double X0, double Y0, double X1, double Y1, double Bend)> cuts, double distance, ParallelOptions options)
    {
        if (lines.Length == 0) return;
        double x0 = double.MaxValue, y0 = x0, x1 = double.MinValue, y1 = x1;
        foreach (var l in lines) for (var i = 0; i < l.Stroke.Points.Length; i += 3) Reach(l.Stroke.Points[i], l.Stroke.Points[i + 1]);
        foreach (var c in cuts) { Reach(c.X0, c.Y0); Reach(c.X1, c.Y1); }
        void Reach(double x, double y) { x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y); }
        double cx = (x0 + x1) / 2, cy = (y0 + y1) / 2, near = 2 * distance, reach = Math.Max(x1 - x0, y1 - y0) / 2 + 2 * near;

        // Sides in the order of the lines, so that each line finds its own again.
        var first = new int[lines.Length + 1]; Parallel.For(0, lines.Length, options, i => first[i + 1] = Sides(lines[i], i, null));
        for (var i = 0; i < lines.Length; i++) first[i + 1] += first[i];
        var sides = new Side[first[^1] + cuts.Count];
        Parallel.For(0, lines.Length, options, i => Sides(lines[i], i, (k, side) => sides[first[i] + k] = side));
        for (var i = 0; i < cuts.Count; i++) sides[first[^1] + i] = Of(cuts[i].X0, cuts[i].Y0, cuts[i].X1, cuts[i].Y1, 0, 0, 1, 0, 1, -1, 2, cuts[i].Bend) ?? default;

        // Each side is entered in every cell of a grid that it passes. A cell is as large as the sides are long on average, so there are not many more
        // entries than sides.
        var grid = near + sides.Sum(s => s.Length) / sides.Length; int Cell(double at) => (int)((at + reach) / grid);
        var cells = new List<long>(4 * sides.Length); var of = new List<int>(4 * sides.Length); var start = new int[sides.Length + 1];
        for (var i = 0; i < sides.Length; start[++i] = cells.Count)
        {
            ref readonly var s = ref sides[i]; if (s.Length == 0) continue;
            for (int x = Cell(s.Left - near), last = Cell(s.Right + near); x <= last; x++)
            {
                // The part of it over this column.
                double from = 0, to = s.Length, enters = x * grid - reach - near - s.X, leaves = enters + grid + 2 * near;
                if (s.Right - s.Left > grid) { var (a, b) = s.Dx > 0 ? (enters / s.Dx, leaves / s.Dx) : (leaves / s.Dx, enters / s.Dx); from = Math.Max(from, a); to = Math.Min(to, b); }
                double v = s.Y + s.Dy * from, w = s.Y + s.Dy * to;
                for (int y = Cell(Math.Min(v, w) - near), top = Cell(Math.Max(v, w) + near); y <= top; y++) { cells.Add((s.Round ? 1L : 0) << 62 | (long)x << 31 | (uint)y); of.Add(i); }
            }
        }
        var keys = cells.ToArray(); var who = of.ToArray(); Array.Sort(keys, who);

        var left = new Stretch[lines.Length][];
        Parallel.For(0, lines.Length, options, i =>
        {
            var gone = new List<(double From, double To)>();
            for (var k = first[i]; k < first[i + 1]; k++) for (var c = start[k]; c < start[k + 1] && !IsGone(sides[k], cells[c], gone); c++) { }
            left[i] = gone.Count == 0 ? lines[i].Stretches : Without(lines[i].Stretches, gone);
        });
        for (var i = 0; i < lines.Length; i++) lines[i].Stretches = left[i];

        // Looks until another one takes all of it: a line may lie on thousands of others, like those of a railing seen from its end.
        bool IsGone(in Side s, long cell, List<(double, double)> gone)
        {
            for (var k = From(cell); k < keys.Length && keys[k] == cell; k++)
            {
                // Each of two round sides lies within the distance from the true line, and its direction within half a turn.
                ref readonly var o = ref sides[who[k]]; var turn = s.Round ? .75 * (o.Bend + s.Bend) : Math.Clamp(2 * distance / Math.Min(o.Whole, s.Whole), Turn, Most);
                if (Math.Abs(o.Dx * s.Dy - o.Dy * s.Dx) <= turn && Before(o, s) && Covers(o, s, s.Round ? near : distance, gone)) return true;
            }
            return false;
        }
        int From(long key) { int low = 0, high = keys.Length; while (low < high) { var middle = (low + high) / 2; if (keys[middle] < key) low = middle + 1; else high = middle; } return low; }
        // Where a side lies on another one. True when all of it does.
        static bool Covers(in Side o, in Side s, double distance, List<(double, double)> gone)
        {
            // Both ends of the other one, along this one and beside it.
            double ox = o.X - s.X, oy = o.Y - s.Y, ex = ox + o.Dx * o.Length, ey = oy + o.Dy * o.Length, a = ox * s.Dx + oy * s.Dy, b = ex * s.Dx + ey * s.Dy, u = oy * s.Dx - ox * s.Dy, v = ey * s.Dx - ex * s.Dy;
            if (b < a) (a, b, u, v) = (b, a, v, u);
            double t0 = Math.Max(0, a), t1 = Math.Min(s.Length, b); if (!(t1 > t0)) return false;
            var slope = (v - u) / (b - a); double low = -distance - u, high = distance - u;
            if (slope == 0) { if (low > 0 || high < 0) return false; }
            else { t0 = Math.Max(t0, a + (slope > 0 ? low : high) / slope); t1 = Math.Min(t1, a + (slope > 0 ? high : low) / slope); if (!(t1 > t0)) return false; }
            if (t1 - t0 >= (1 - 1e-9) * s.Length) { gone.Add((s.From, s.To)); return true; }
            double f = (s.To - s.From) / s.Length, x = s.From + f * t0, y = s.From + f * t1; gone.Add(x < y ? (x, y) : (y, x)); return false;
        }
        bool Before(in Side a, in Side b)
        {
            if (a.Rank != b.Rank) return a.Rank > b.Rank;
            Line p = lines[a.Line], q = lines[b.Line];
            return p.Stroke.Near != q.Stroke.Near ? p.Stroke.Near > q.Stroke.Near : p.Stroke.Length != q.Stroke.Length ? p.Stroke.Length > q.Stroke.Length : p.Order != q.Order ? p.Order < q.Order : a.Z != b.Z ? a.Z > b.Z : a.From < b.From;
        }
        // Counts the sides of a line that are drawn, and hands them out.
        int Sides(Line line, int index, Action<int, Side>? found)
        {
            var p = line.Stroke.Points; var n = 0; double at = 0;
            for (var i = 3; i < p.Length; i += 3)
            {
                double x = p[i] - p[i - 3], y = p[i + 1] - p[i - 2], z = p[i + 2] - p[i - 1], from = at / line.Stroke.Length; at += Math.Sqrt(x * x + y * y + z * z); var to = at / line.Stroke.Length;
                var bend = found is null || !line.Round ? 0 : Bend(i > 3 ? (p[i - 6], p[i - 5]) : null, (p[i - 3], p[i - 2]), (p[i], p[i + 1]), i + 3 < p.Length ? (p[i + 3], p[i + 4]) : null, distance);
                foreach (var s in line.Stretches)
                {
                    if (s.To <= from || s.From >= to || Of(p[i - 3], p[i - 2], p[i], p[i + 1], (p[i - 1] + p[i + 2]) / 2, from, to, Math.Max(s.From, from), Math.Min(s.To, to), index, s.Visible ? 1 : 0, bend) is not { } side) continue;
                    found?.Invoke(n, side); n++;
                }
            }
            return n;
        }
        // The part from..to of a side that runs from f0 to f1. None when the side has no direction.
        Side? Of(double ax, double ay, double bx, double by, double z, double f0, double f1, double from, double to, int line, int rank, double bend)
        {
            double dx = bx - ax, dy = by - ay, length = Math.Sqrt(dx * dx + dy * dy); if (!(length > 1e-3 * distance)) return null;
            dx /= length; dy /= length; double t0 = (from - f0) / (f1 - f0) * length, t1 = (to - f0) / (f1 - f0) * length;
            return new(ax + t0 * dx - cx, ay + t0 * dy - cy, z, dx, dy, t1 - t0, length, from, to, line, rank, bend);
        }
    }

    /// <summary>One pass over both: a sheet seen edge-on can hide the line under it a thousand times.</summary>
    private static Stretch[] Without(Stretch[] stretches, List<(double From, double To)> gone)
    {
        gone.Sort(); var n = 0;
        for (var i = 0; i < gone.Count; i++) if (n > 0 && gone[i].From <= gone[n - 1].To) gone[n - 1] = (gone[n - 1].From, Math.Max(gone[n - 1].To, gone[i].To)); else gone[n++] = gone[i];
        var left = new List<Stretch>(); var k = 0;
        foreach (var one in stretches.OrderBy(s => s.From))
        {
            var at = one.From; while (k < n && gone[k].To <= at) k++;
            for (var i = k; i < n && gone[i].From < one.To; i++) { if (gone[i].From > at) left.Add(one with { From = at, To = gone[i].From }); at = gone[i].To; }
            if (at < one.To) left.Add(one with { From = at });
        }
        return [.. left];
    }
}
