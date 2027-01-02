using M2DPlus.Core.Experimental.SurfaceMeshing;

namespace M2DPlus.Core.Experimental.IntervalVisibility;

/// <summary>Where the plane cuts an object, with the material on the left. Around a hole the loop runs clockwise.</summary>
/// <param name="Points">x, y in the view. The last joins the first when closed.</param>
/// <param name="Faces">The face that each side runs through. -1 along the border of the crop.</param>
public sealed record CutLoop(double[] Points, int[] Faces, bool Closed)
{
    public CutRun[] Runs { get; init; } = [];
}

/// <summary>Sides of a loop that run through one face, one after another.</summary>
/// <param name="To">The side behind the last.</param>
/// <param name="Curves">Where the plane cuts a round face, in the space of the object: one after another, from the start of the first side to the end of the
/// last. Where the crop ends them they meet its border exactly, a little beside the corner there, and the border has lines that go on from that. None where
/// the sides are all there is.</param>
public readonly record struct CutRun(int From, int To, CurveData[] Curves);

/// <summary>A piece of the material that is cut, as far as the crop shows it: its outline, then its holes. What is cut of a sheet is a line
/// without material.</summary>
/// <param name="Area">0 without material.</param>
public sealed record CutRegion(CutLoop[] Loops, double Area)
{
    /// <summary>From the loops of one object. Those of its bodies may cross each other, so each outline is cropped by itself, with its holes.</summary>
    /// <param name="body">That of a loop.</param>
    /// <param name="round">The face of a side when it is round, or -1.</param>
    /// <param name="solid">There is material in them.</param>
    internal static CutRegion[] Of(List<CutLoop> loops, Func<CutLoop, int> body, Func<int, int> round, bool solid, DrawnView view) =>
        [.. InOrder(solid ? Regions(loops, body, view).SelectMany(r => Regions(Cropped([.. r.Loops], round, true, view), _ => 0, view)) : Cropped(loops, round, false, view).Select(l => new CutRegion([l], 0)))];

    private static List<CutLoop> Cropped(List<CutLoop> loops, Func<int, int> round, bool solid, DrawnView view)
    {
        foreach (var (a, b, c) in new[] { (1, 0, view.X0), (-1, 0, -view.X1), (0, 1, view.Y0), (0, -1, -view.Y1) }) loops = Clip(loops, round, a, b, c, view.Tolerance, solid);
        return [.. loops.Select(l => Cleaned(l, round, view.Mesh / 100)).OfType<CutLoop>()];
    }

    /// <summary>Outlines with their holes.</summary>
    private static IEnumerable<CutRegion> Regions(List<CutLoop> loops, Func<CutLoop, int> body, DrawnView view)
    {
        var sizes = loops.ConvertAll(Size); var bodies = loops.ConvertAll(l => body(l)); var least = view.Tolerance * view.Tolerance; var holes = new List<int>[loops.Count];
        var outlines = Enumerable.Range(0, loops.Count).Where(i => sizes[i] > least).OrderBy(i => sizes[i]).ToArray();
        for (var h = 0; h < holes.Length; h++)
        {
            if (!(sizes[h] < -least)) continue;
            // The smallest outline around a hole is the one it is in. One of its own body goes first: another body may be in the way.
            int Around(bool own) => outlines.FirstOrDefault(i => bodies[i] == bodies[h] == own && sizes[i] > -sizes[h] && Contains(loops[i], loops[h]), -1);
            var at = Around(true); if (at < 0) at = Around(false); if (at >= 0) (holes[at] ??= []).Add(h);
        }
        return outlines.Select(i => new CutRegion([loops[i], .. (holes[i] ?? []).Select(h => loops[h])], sizes[i] + (holes[i] ?? []).Sum(h => sizes[h]))).Where(r => r.Area > least);
    }

    private static IEnumerable<CutRegion> InOrder(IEnumerable<CutRegion> regions) =>
        regions.Select(r => (Region: r, X: Least(r.Loops[0], 0), Y: Least(r.Loops[0], 1))).OrderBy(r => r.X).ThenBy(r => r.Y).ThenBy(r => r.Region.Area).Select(r => r.Region);
    private static double Least(CutLoop l, int axis) { var least = double.MaxValue; for (var i = axis; i < l.Points.Length; i += 2) least = Math.Min(least, l.Points[i]); return least; }

    /// <summary>Above zero for an outline, below for a hole.</summary>
    private static double Size(CutLoop l)
    {
        var p = l.Points; double x = p[0], y = p[1], sum = 0;
        for (var i = 2; i + 3 < p.Length; i += 2) sum += (p[i] - x) * (p[i + 3] - y) - (p[i + 2] - x) * (p[i + 1] - y);
        return sum / 2;
    }

    /// <summary>Asked in the middle of the longest side, because a hole may touch its outline at a corner.</summary>
    private static bool Contains(CutLoop outline, CutLoop hole)
    {
        var p = hole.Points; double longest = -1, x = 0, y = 0;
        for (int i = p.Length - 2, j = 0; j < p.Length; i = j, j += 2)
        {
            double dx = p[j] - p[i], dy = p[j + 1] - p[i + 1], l = dx * dx + dy * dy;
            if (l > longest) { longest = l; x = (p[i] + p[j]) / 2; y = (p[i + 1] + p[j + 1]) / 2; }
        }
        p = outline.Points; var inside = false;
        for (int i = p.Length - 2, j = 0; j < p.Length; i = j, j += 2)
            if (p[i + 1] > y != p[j + 1] > y && x < p[i] + (y - p[i + 1]) / (p[j + 1] - p[i + 1]) * (p[j] - p[i])) inside = !inside;
        return inside;
    }

    /// <summary>A part of a loop on the side that stays.</summary>
    private sealed class Run { internal readonly List<double> Points = []; internal readonly List<int> Faces = []; }

    /// <summary>Keeps what lies on one side of a line, where a x + b y is at least c. Where material is cut off, its new border runs along the
    /// line, from where a loop leaves to the next place where one comes back. Both are met in the same order on the way along the line.</summary>
    /// <param name="a">1, 0 or -1, as b. One of them is 0.</param>
    /// <param name="tolerance">What lies this little beyond the line lies on it: a wall that ends at the crop ends there, and is not cropped. So does a
    /// side this near to it with its material beyond, and nothing of that is left: a hollow that ends at the crop is open. Only a round one that goes on
    /// into the view stays whole: it just touches the line.</param>
    private static List<CutLoop> Clip(List<CutLoop> loops, Func<int, int> round, double a, double b, double c, double tolerance, bool material)
    {
        var kept = new List<CutLoop>(); var runs = new List<Run>();
        foreach (var loop in loops)
        {
            var p = loop.Points; var n = p.Length / 2; int Next(int i) => (i + 1) % n;
            double Height(int i) => a * p[2 * i] + b * p[2 * i + 1] - c; double Along(int i) => b * p[2 * i] - a * p[2 * i + 1];
            void Lay(int i) { if (Height(i) == 0) return; if (p == loop.Points) p = [.. p]; p[a != 0 ? 2 * i : 2 * i + 1] = (a + b) * c; }
            // On the way along the line what stays is on the left, as the material of a side is.
            bool IsTurned(int i) => material && Along(Next(i)) < Along(i);
            bool IsOut(int i) { double from = Height(i), to = Height(Next(i)); return from <= 0 && to <= 0 && (from < 0 || to < 0 || IsTurned(i)); }
            for (var i = 0; i < n; i++) if (Height(i) < 0 && Height(i) >= -tolerance) Lay(i);
            bool GoesOn(int side)
            {
                var face = round(loop.Faces[side]); if (face < 0) return false;
                foreach (var step in new[] { 1, n - 1 })
                    for (var i = (side + step) % n; i != side && round(loop.Faces[i]) == face; i = (i + step) % n) if (Math.Max(Height(i), Height(Next(i))) > tolerance) return true;
                return false;
            }
            for (var i = 0; i < loop.Faces.Length; i++) if (IsTurned(i) && Math.Abs(Height(i)) <= tolerance && Math.Abs(Height(Next(i))) <= tolerance && !GoesOn(i)) { Lay(i); Lay(Next(i)); }
            // A closed loop is followed from where it comes in. An open one may begin inside.
            var start = 0; if (loop.Closed) while (start < n && (IsOut(start) || Height(start) >= 0 && !IsOut((start + n - 1) % n))) start++;
            if (start == n) { if (!IsOut(0)) kept.Add(loop with { Points = p }); continue; }
            Run? run = null;
            for (var k = 0; k < loop.Faces.Length; k++)
            {
                int i = (start + k) % n, j = Next(i); if (IsOut(i)) { run = null; continue; }
                double from = Height(i), to = Height(j), t = from / (from - to); void Put(double x, double y) { run!.Points.Add(x); run.Points.Add(y); }
                void Corner(int at) => Put(p[2 * at], p[2 * at + 1]); void Crossing() => Put(p[2 * i] + t * (p[2 * j] - p[2 * i]), p[2 * i + 1] + t * (p[2 * j + 1] - p[2 * i + 1]));
                if (run is null) { runs.Add(run = new()); if (from < 0) Crossing(); else Corner(i); }
                run.Faces.Add(loop.Faces[i]); if (to < 0) { Crossing(); run = null; } else Corner(j);
            }
        }
        if (!material) { kept.AddRange(runs.Select(r => new CutLoop([.. r.Points], [.. r.Faces], false))); return kept; }

        var ends = runs.OrderBy(r => b * r.Points[^2] - a * r.Points[^1]).ToArray(); var starts = runs.OrderBy(r => b * r.Points[0] - a * r.Points[1]).ToArray();
        var next = new Dictionary<Run, Run>(); for (var i = 0; i < ends.Length; i++) next.Add(ends[i], starts[i]);
        foreach (var first in runs)
        {
            var points = new List<double>(); var faces = new List<int>();
            for (var at = first; next.Remove(at, out var then); at = then) { points.AddRange(at.Points); faces.AddRange(at.Faces); faces.Add(-1); }
            if (points.Count > 0) kept.Add(new([.. points], [.. faces], true));
        }
        return kept;
    }

    /// <summary>Without the sides that are too short to matter, and without spikes between flat faces: there the loop comes back the way it went, and Rhino makes
    /// no hatch of it. Null when nothing is left.</summary>
    private static CutLoop? Cleaned(CutLoop loop, Func<int, int> round, double shortest)
    {
        var p = loop.Points; var points = new List<double>(p.Length); var faces = new List<int>(loop.Faces.Length);
        bool Near(double x, double y, int i) => (points[i] - x) * (points[i] - x) + (points[i + 1] - y) * (points[i + 1] - y) < shortest * shortest;
        for (var i = 0; i < p.Length; i += 2)
        {
            var side = i / 2 < loop.Faces.Length; // none begins where an open line ends
            if (points.Count > 0 && Near(p[i], p[i + 1], points.Count - 2)) { if (side) faces[^1] = loop.Faces[i / 2]; else faces.RemoveAt(faces.Count - 1); continue; }
            points.Add(p[i]); points.Add(p[i + 1]); if (side) faces.Add(loop.Faces[i / 2]);
        }
        while (loop.Closed && points.Count > 2 && Near(points[^2], points[^1], 0)) { points.RemoveRange(points.Count - 2, 2); faces.RemoveAt(faces.Count - 1); }
        for (var i = 0; loop.Closed && i < points.Count; i += 2)
        {
            int before = (i + points.Count - 2) % points.Count, after = (i + 2) % points.Count; if (round(faces[before / 2]) >= 0 || round(faces[i / 2]) >= 0) continue;
            double ax = points[before] - points[i], ay = points[before + 1] - points[i + 1], bx = points[after] - points[i], by = points[after + 1] - points[i + 1], a = ax * ax + ay * ay, b = bx * bx + by * by, beside = ax * by - ay * bx;
            if (ax * bx + ay * by <= 0 || beside * beside >= shortest * shortest * Math.Max(a, b)) continue;
            // The longer side stays, up to beside the end of the shorter one. That end moves onto it, or step by step a taper of many sides would be lost as well.
            // When both ended in one place, one corner is enough there.
            var (end, t, dx, dy) = a < b ? (before, (ax * bx + ay * by) / b, bx, by) : (after, (ax * bx + ay * by) / a, ax, ay); (points[end], points[end + 1]) = (points[i] + t * dx, points[i + 1] + t * dy);
            if (a < b) faces[before / 2] = faces[i / 2]; points.RemoveRange(i, 2); faces.RemoveAt(i / 2); (before, after) = ((i + points.Count - 2) % points.Count, i % points.Count);
            if (Near(points[after], points[after + 1], before)) { faces[before / 2] = faces[after / 2]; points.RemoveRange(after, 2); faces.RemoveAt(after / 2); }
            if (points.Count < 6) return null; i = -2;
        }
        return points.Count < (loop.Closed ? 6 : 4) ? null : points.Count == p.Length ? loop : new([.. points], [.. faces], loop.Closed);
    }
}
