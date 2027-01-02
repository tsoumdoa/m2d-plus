using System.Runtime.InteropServices;

namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>The triangles of one face after another. For one thread.</summary>
internal sealed class FaceMesher(double tolerance, Effort effort)
{
    /// <summary>Grid points this close to the boundary (in steps) are left out.</summary>
    private const double Clear = .4;

    /// <summary>Aim a little under the tolerance: the check looks at a few places in each triangle only.</summary>
    internal const double Allowed = .92;
    private readonly double _allowed = Allowed * tolerance;

    private readonly PlaneMesh _plane = new();
    private readonly SurfaceEvaluator _surface = new(effort);
    private readonly CurveEvaluator _trim = new(effort);
    private readonly List<double> _corners = []; // x, y of the loops
    private readonly List<int> _loops = [];
    private readonly List<Vec> _points = [];
    private readonly List<double> _parameters = [], _onTrim = []; // of a curved face
    private readonly List<int> _trims = [];
    private bool[] _near = [];
    private FaceGrid _grid = null!;

    internal FaceMesh Make(BodyWork work, int f)
    {
        _grid = work.Grids[f];
        if (_grid.Nothing) return new([], []);
        _corners.Clear(); _loops.Clear(); _points.Clear(); _parameters.Clear(); _onTrim.Clear(); _trims.Clear();
        var face = work.Body.Faces[f];
        _surface.Bind(face.Surface);
        var number = work.FirstTrim[f];
        foreach (var loop in face.Loops)
        {
            // A pole is where the edge before it ends.
            var first = _points.Count; var before = Array.FindLast(loop, t => t.Edge >= 0)!;
            foreach (var trim in loop)
            {
                // Every trim adds all its corners but the last, which the next one starts with.
                _trims.Add(_points.Count);
                if (trim.Edge < 0) { if (!_grid.Flat) AddPole(trim, work.Ends[2 * before.Edge + (before.Reversed ? 0 : 1)]); }
                else if (_grid.Flat) AddFlat(work, trim);
                else foreach (var corner in work.Corners[number].AsSpan()[..^1]) Add(corner.X, corner.Y, corner.Point, corner.At);
                if (trim.Edge >= 0) before = trim;
                number++;
            }
            _loops.Add(first); _loops.Add(_points.Count - first);
        }
        _trims.Add(_points.Count);
        // A boundary that encloses nothing is no failure: it gives no triangles.
        if (!_plane.Build(CollectionsMarshal.AsSpan(_corners), CollectionsMarshal.AsSpan(_loops), effort.Spend)) throw new BadGeometry(_plane.Failure!);
        if (!(_plane.Cell * LongestStep() <= tolerance)) throw new BadGeometry("a face is too long for its narrow parts");
        for (var i = _points.Count; i < _plane.PointCount; i++) { _points.Add(Crossing(i)); var (x, y) = _plane.Point(i); Parameters(x, y); }
        if (!_grid.Flat) { Fill(); Refine(); }

        var triangles = _plane.Triangles(); var kept = 0; List<int>? atPoles = null;
        for (var i = 0; i < triangles.Length; i += 3)
        {
            int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
            if (_points[a] == _points[b] || _points[b] == _points[c] || _points[c] == _points[a]) { if (!_grid.Flat) (atPoles ??= []).AddRange([a, b, c]); continue; }
            triangles[kept++] = a; triangles[kept++] = b; triangles[kept++] = c;
        }
        Array.Resize(ref triangles, kept);
        var points = new double[3 * _points.Count];
        for (var i = 0; i < _points.Count; i++) { points[3 * i] = _points[i].X; points[3 * i + 1] = _points[i].Y; points[3 * i + 2] = _points[i].Z; }
        return new(points, triangles) { Parameters = [.. _parameters], Trims = [.. _trims], OnTrim = [.. _onTrim], AtPoles = atPoles is null ? [] : [.. atPoles] };
    }

    private void Add(double x, double y, Vec point, double onTrim = 0)
    {
        effort.Spend(4); _corners.Add(x); _corners.Add(y); _points.Add(point);
        if (!_grid.Flat) { Parameters(x, y); _onTrim.Add(onTrim); }
    }
    private void Parameters(double x, double y) { if (!_grid.Flat) { _parameters.Add(U(x)); _parameters.Add(V(y)); } }

    /// <summary>The length in space of a step along the boundary. Only steps in a straight direction are long, and those are along it too.</summary>
    private double LongestStep()
    {
        var longest = 0d;
        for (var i = 1; i < _points.Count; i++)
        {
            double dx = _corners[2 * i] - _corners[2 * i - 2], dy = _corners[2 * i + 1] - _corners[2 * i - 1], square = dx * dx + dy * dy;
            if (square > 0) longest = Math.Max(longest, Math.Sqrt(Square(_points[i] - _points[i - 1]) / square));
        }
        return longest;
    }

    /// <summary>A flat face ends at its edges, also where the model has them beside the trims within the plane: the neighbour and the drawn
    /// line end there too. An edge may be off the plane by about as much as it states. (Rhino states what it saw at a few places. That is up to
    /// half of the most.)</summary>
    private void AddFlat(BodyWork work, TrimData trim)
    {
        var points = work.Points[trim.Edge]; var n = points.Length - 1;
        for (var i = 0; i < n; i++)
        {
            var p = points[trim.Reversed ? n - i : i]; var d = p - _grid.Origin;
            double x = Vec.Dot(d, _grid.Right), y = Vec.Dot(d, _grid.Up);
            var flat = Lift(x, y); var off = (p - flat).Length;
            if (!(off <= 2 * work.Body.Edges[trim.Edge].Tolerance + tolerance)) throw new BadGeometry("an edge is not on its flat face");
            Add(x, y, off > TrimFollower.Loose * tolerance ? flat : p);
        }
    }

    /// <summary>A pole is one place in space but a whole side in parameters. It gets a corner at each grid line.</summary>
    private void AddPole(TrimData trim, Vec place)
    {
        var c = trim.Curve; _trim.Bind(c);
        for (var i = 0; i < c.Points.Length; i += 3) Check(c.Points[i] / c.Points[i + 2], c.Points[i + 1] / c.Points[i + 2]);
        _trim.At(_trim.Start, 0);
        double x = X(_trim.P.X), y = Y(_trim.P.Y);
        _trim.At(_trim.End, 0);
        double x1 = X(_trim.P.X), y1 = Y(_trim.P.Y);
        Add(x, y, place, _trim.Start);
        var inX = Math.Abs(x1 - x) > Math.Abs(y1 - y);
        double from = inX ? x : y, to = inX ? x1 : y1;
        int step = from < to ? 1 : -1, i0 = step > 0 ? (int)Math.Floor(from + .1) + 1 : (int)Math.Ceiling(from - .1) - 1;
        for (var i = i0; (to - i) * step > .1; i += step)
        {
            var t = (i - from) / (to - from);
            double px = x + t * (x1 - x), py = y + t * (y1 - y);
            Check(U(px), V(py)); Add(px, py, place, _trim.Start + t * (_trim.End - _trim.Start));
        }

        void Check(double u, double v)
        {
            At(u, v, 0);
            if (!((_surface.P - place).Length <= .75 * tolerance)) throw new BadGeometry("a trim without an edge is not at a pole");
        }
    }

    // Triangles are made in steps, where the grid is even.
    private double X(double u) => FaceGrid.ToSteps(_grid.U, u);
    private double Y(double v) => FaceGrid.ToSteps(_grid.V, v);
    private double U(double x) => FaceGrid.FromSteps(_grid.U, x);
    private double V(double y) => FaceGrid.FromSteps(_grid.V, y);

    private void At(double u, double v, int order) =>
        _surface.At(Math.Clamp(u, _surface.U0, _surface.U1), Math.Clamp(v, _surface.V0, _surface.V1), order);

    private Vec Lift(double x, double y)
    {
        if (_grid.Flat) return _grid.Origin + _grid.Right * x + _grid.Up * y;
        At(U(x), V(y), 0);
        return _surface.P;
    }

    /// <summary>Two sides cross where they are almost the same line. The point goes on those sides, as the neighbours have them, not on the surface.</summary>
    private Vec Crossing(int point)
    {
        var (x, y) = _plane.Point(point);
        double near = double.MaxValue, next = near; Vec a = default, b = default;
        for (var l = 0; l < _loops.Count; l += 2)
            for (int i = 0, n = _loops[l + 1], first = _loops[l]; i < n; i++)
            {
                effort.Spend(1);
                int from = first + i, to = first + (i + 1) % n;
                double ax = _corners[2 * from], ay = _corners[2 * from + 1], dx = _corners[2 * to] - ax, dy = _corners[2 * to + 1] - ay, square = dx * dx + dy * dy;
                if (square == 0) continue;
                var t = Math.Clamp(((x - ax) * dx + (y - ay) * dy) / square, 0, 1);
                double ex = ax + t * dx - x, ey = ay + t * dy - y, d = ex * ex + ey * ey;
                if (d >= next) continue;
                var p = _points[from] + (_points[to] - _points[from]) * t;
                if (d < near) { next = near; b = a; near = d; a = p; } else { next = d; b = p; }
            }
        return (a + b) * .5;
    }

    /// <summary>Adds the grid points inside the face.</summary>
    private void Fill()
    {
        int nu = _grid.U.Length, nv = _grid.V.Length;
        if (nu <= 2 || nv <= 2) return;
        if (_near.Length < nu * nv) _near = new bool[nu * nv]; else Array.Clear(_near, 0, nu * nv);
        for (var l = 0; l < _loops.Count; l += 2)
            for (int i = 0, n = _loops[l + 1], first = _loops[l]; i < n; i++)
            {
                int a = 2 * (first + i), b = 2 * (first + (i + 1) % n);
                double ax = _corners[a], ay = _corners[a + 1], dx = _corners[b] - ax, dy = _corners[b + 1] - ay, square = dx * dx + dy * dy;
                int x0 = Math.Max(1, (int)Math.Ceiling(Math.Min(ax, ax + dx) - Clear)), x1 = Math.Min(nu - 2, (int)Math.Floor(Math.Max(ax, ax + dx) + Clear));
                int y0 = Math.Max(1, (int)Math.Ceiling(Math.Min(ay, ay + dy) - Clear)), y1 = Math.Min(nv - 2, (int)Math.Floor(Math.Max(ay, ay + dy) + Clear));
                effort.Spend(1 + Math.Max(0, x1 - x0 + 1L) * Math.Max(0, y1 - y0 + 1));
                for (var x = x0; x <= x1; x++)
                    for (var y = y0; y <= y1; y++)
                    {
                        var t = square > 0 ? Math.Clamp(((x - ax) * dx + (y - ay) * dy) / square, 0, 1) : 0;
                        double ex = ax + t * dx - x, ey = ay + t * dy - y;
                        if (ex * ex + ey * ey < Clear * Clear) _near[x * nv + y] = true;
                    }
            }
        for (var x = 1; x < nu - 1; x++)
            for (var k = 1; k < nv - 1; k++)
            {
                var y = (x & 1) == 1 ? k : nv - 1 - k; // back and forth, each point next to the last
                if (!_near[x * nv + y]) Insert(x, y);
            }
    }

    private bool Insert(double x, double y)
    {
        var i = _plane.Add(x, y);
        if (i < 0) return false;
        if (i != _points.Count) throw new InvalidOperationException();
        _points.Add(Lift(x, y)); Parameters(x, y);
        return true;
    }

    /// <summary>Adds points where a triangle is too far from the surface.</summary>
    private void Refine()
    {
        var most = 20L * _points.Count + 5000;
        while (_plane.TryTake(out var a, out var b, out var c))
        {
            effort.Spend(4);
            Vec pa = _points[a], pb = _points[b], pc = _points[c];
            if (pa == pb || pb == pc || pc == pa) continue;
            double ab = Square(pb - pa), bc = Square(pc - pb), ca = Square(pa - pc), longest = Math.Max(ab, Math.Max(bc, ca));
            if (longest <= 2 * tolerance * tolerance) continue; // no place inside is further than this from a corner
            var (ax, ay) = _plane.Point(a); var (bx, by) = _plane.Point(b); var (cx, cy) = _plane.Point(c);
            if (_points.Count > most) throw new BadGeometry("a face needs too many points");
            if (Fold(_grid.FoldU, ax, ay, bx, by, cx, cy, false) || Fold(_grid.FoldV, ay, ax, by, bx, cy, cx, true)) continue;
            double worst = _allowed, x = 0, y = 0; var found = false;
            void Look(double atX, double atY, Vec flat)
            {
                var d = Distance(atX, atY, flat, longest);
                if (d > worst) { worst = d; x = atX; y = atY; found = true; }
            }
            // The triangles on both sides share a side, so one of them looks at it.
            if (a < b) Look((ax + bx) / 2, (ay + by) / 2, (pa + pb) * .5);
            if (b < c) Look((bx + cx) / 2, (by + cy) / 2, (pb + pc) * .5);
            if (c < a) Look((cx + ax) / 2, (cy + ay) / 2, (pc + pa) * .5);
            Look((ax + bx + cx) / 3, (ay + by + cy) / 3, (pa + pb + pc) * (1 / 3d));
            if (!found && Turned(pa, pb, pc, longest, (ax + bx + cx) / 3, (ay + by + cy) / 3))
            {
                found = true;
                (x, y) = ab == longest ? ((ax + bx) / 2, (ay + by) / 2) : bc == longest ? ((bx + cx) / 2, (by + cy) / 2) : ((cx + ax) / 2, (cy + ay) / 2);
            }
            if (!found) continue;
            if (Insert(x, y)) continue;
            // That was the middle of a boundary side, which stays: the edge and the trim were compared with it already. A point inside may still help the rest of the triangle.
            double midX = (ax + bx + cx) / 3, midY = (ay + by + cy) / 3;
            if ((Distance(midX, midY, (pa + pb + pc) * (1 / 3d), longest) > _allowed || Turned(pa, pb, pc, longest, midX, midY)) && !Insert(midX, midY))
                throw new BadGeometry("a triangle stays too far from its surface");
        }
    }

    /// <summary>Whether a triangle shows the back of its surface, which it does where it lies over other ones or across the boundary.
    /// One that is thinner than the tolerance may.</summary>
    private bool Turned(Vec a, Vec b, Vec c, double longest, double x, double y)
    {
        var n = Vec.Cross(b - a, c - a);
        if (Square(n) <= _allowed * _allowed * longest) return false;
        At(U(x), V(y), 1);
        return Vec.Dot(n, Vec.Cross(_surface.Du, _surface.Dv)) < 0;
    }

    /// <summary>Cuts a triangle that lies across a fold. False when it does not, or has corners there already.</summary>
    private bool Fold(bool[] folds, double a, double a1, double b, double b1, double c, double c1, bool swapped)
    {
        double low = Math.Min(a, Math.Min(b, c)), high = Math.Max(a, Math.Max(b, c)), margin = .01 * (high - low);
        effort.Spend((long)(high - low));
        for (var line = Math.Max(1, (int)low); line < folds.Length - 1 && line < high - margin; line++)
        {
            if (!folds[line] || line <= low + margin) continue;
            if (Cut(a, a1, b, b1) || Cut(b, b1, c, c1) || Cut(c, c1, a, a1)) return true;

            bool Cut(double p, double p1, double q, double q1)
            {
                if ((p - line) * (q - line) >= 0 || Math.Min(Math.Abs(p - line), Math.Abs(q - line)) < margin) return false;
                var across = p1 + (q1 - p1) * (line - p) / (q - p);
                return swapped ? Insert(across, line) : Insert(line, across);
            }
        }
        return false;
    }

    private static double Square(Vec a) => Vec.Dot(a, a);

    /// <summary>From a place on a flat triangle to the surface, given about where that is in parameters.</summary>
    private double Distance(double x, double y, Vec flat, double longest)
    {
        double u = U(x), v = V(y), best = double.MaxValue;
        for (var round = 0; ; round++)
        {
            At(u, v, 1);
            Vec d = flat - _surface.P; var square = Square(d);
            if (square <= _allowed * _allowed) return 0;
            best = Math.Min(best, square);
            Vec du = _surface.Du, dv = _surface.Dv, n = Vec.Cross(du, dv); var area = Square(n);
            double e = Square(du), g = Square(dv);
            if (area <= 1e-18 * e * g) return Math.Sqrt(best);
            var across = Vec.Dot(d, n); across *= across / area; // squared distance to the tangent plane
            var along = square - across;
            // Parameters this uneven say little about where the closest place is.
            if (round == 0 && along > .16 * longest) return Math.Sqrt(square);
            if (round == 5 || along <= .01 * across) return Math.Sqrt(best);
            double f = Vec.Dot(du, dv), p = Vec.Dot(d, du), q = Vec.Dot(d, dv);
            u += (p * g - q * f) / area; v += (q * e - p * f) / area;
        }
    }
}
