namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>
/// Cuts a curve, or a surface in one direction, into as few straight steps as its tolerance allows. The curve is described by
/// cells: how strongly it bends in each, and how many steps each needs for other reasons. Sharp corners always get a cut.
/// </summary>
internal sealed class Steps
{
    private const int Most = 200_000;
    private double[] _end = new double[64], _bend = new double[64], _need = new double[64];
    private int _cells;
    private double _start;
    private readonly List<double> _breaks = [];

    internal void Begin(double start) { _start = start; _cells = 0; _breaks.Clear(); }

    /// <param name="end">Where this cell ends. It starts where the last one ended.</param>
    /// <param name="bend">The largest second derivative square to the curve.</param>
    /// <param name="need">The least number of steps for this cell alone, as a fraction.</param>
    internal void Cell(double end, double bend, double need)
    {
        if (_cells == _end.Length) { Array.Resize(ref _end, 2 * _cells); Array.Resize(ref _bend, 2 * _cells); Array.Resize(ref _need, 2 * _cells); }
        var width = end - (_cells == 0 ? _start : _end[_cells - 1]);
        if (!(width > 0)) return;
        _end[_cells] = end; _bend[_cells] = bend; _need[_cells++] = need / width;
    }

    internal void Break(double at) => _breaks.Add(at);

    /// <summary>The number of steps.</summary>
    internal int Count(double tolerance)
    {
        double from = _start; int total = 0, cell = 0;
        for (var i = 0; i <= _breaks.Count; i++) { var to = i < _breaks.Count ? _breaks[i] : _end[_cells - 1]; total += Walk(ref cell, from, to, tolerance, 1, null); from = to; }
        return total;
    }

    /// <summary>Writes every cut, from the start to the end of the curve. Breaks must be in order.</summary>
    internal void Place(double tolerance, List<double> cuts)
    {
        cuts.Clear(); cuts.Add(_start);
        double from = _start; var cell = 0;
        for (var i = 0; i <= _breaks.Count; i++)
        {
            var to = i < _breaks.Count ? _breaks[i] : _end[_cells - 1];
            var n = Walk(ref cell, from, to, tolerance, 1, null);
            if (n > 1)
            {
                // The same number of steps, all a little smaller, instead of a short one at the end.
                double lo = (n - 1d) / n * .5, hi = 1;
                for (var k = 0; k < 12; k++) { var mid = (lo + hi) / 2; if (Walk(ref cell, from, to, tolerance, mid, null) <= n) hi = mid; else lo = mid; }
                Walk(ref cell, from, to, tolerance, hi, cuts);
            }
            cuts.Add(to); from = to;
        }
    }

    /// <summary>Takes the longest allowed steps. <paramref name="size"/> makes all of them smaller in proportion.</summary>
    private int Walk(ref int first, double from, double to, double tolerance, double size, List<double>? cuts)
    {
        tolerance *= size * size;
        while (first < _cells - 1 && _end[first] <= from) first++; // stretches come in order
        var cell = first;
        double start = from, at = from, sum = 0, most = 0, used = 0; var n = 1;
        while (true)
        {
            double bend = _bend[cell], need = _need[cell], end = cell == _cells - 1 ? to : Math.Min(to, _end[cell]);
            most = Math.Max(most, bend);
            // A chord of length h lies at most h² most / 8 off, and also at most h / 4 times the sum of all bending along it.
            // The second is the smaller one where a tight bend sits between straight parts.
            var a = most > 0 ? Math.Sqrt(8 * tolerance / most) : double.PositiveInfinity;
            var half = (sum - bend * (at - start)) / 2;
            var b = bend > 0 ? (Math.Sqrt(half * half + 4 * tolerance * bend) - half) / bend : sum > 0 ? 4 * tolerance / sum : double.PositiveInfinity;
            var next = start + Math.Max(a, b);
            if (need > 0) next = Math.Min(next, at + (size - used) / need);
            if (next >= end - 1e-9 * (to - from))
            {
                if (end >= to) return n;
                sum += bend * (end - at); used += need * (end - at); at = end; cell++;
                continue;
            }
            next = Math.Max(next, at);
            if (++n > Most || !(next > start)) throw new BadGeometry("a curve or surface needs too many steps");
            cuts?.Add(next);
            start = at = next; sum = most = used = 0;
        }
    }
}
