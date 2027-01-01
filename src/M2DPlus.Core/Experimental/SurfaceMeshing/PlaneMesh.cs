namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>
/// Triangles inside closed loops in the plane: Delaunay, except where a side of a loop must be kept. Points can be added until the
/// triangles are good enough. The same input always gives the same triangles. One instance can be built again and again, by one
/// thread at a time, to reuse its memory.
/// </summary>
/// <remarks>
/// Points are rounded to a grid of 2^30 steps across the loops, so every decision is exact integer arithmetic: triangles cannot
/// overlap and flipping always ends. A square around everything is triangulated, so a walk to a point never leaves the triangles.
/// </remarks>
public sealed class PlaneMesh
{
    // The square reaches from -Square to Square. Differences stay below 1.5 * 2^30: a cross product fits a long and a circle test
    // an Int128.
    private const int Square = 5 << 27, SquareCorners = 4, MaxPoints = 1 << 24;

    // Flags of a side, and of a triangle. A side is kept when a loop runs along it, and is a wall when an odd number do.
    private const int Kept = 1, Wall = 2, Inside = 1, Queued = 2;
    private enum Place { Within, OnSide, OnPoint }

    // Eight numbers per triangle: three corners (anticlockwise), its flags, three links, the next triangle in the queue. Side e runs
    // from the corner at e to the next corner; its link, at e + 4, is the same side in the neighbour times 4, plus the side's flags.
    // Triangle 0 is not real: it is the neighbour of the square's sides, so that no link needs a check.
    private int[] _cells = new int[8 * 256];
    private int _cellCount;

    // x, y on the grid: the square's corners, then the points as the caller counts them.
    private int[] _grid = new int[2 * 128];
    private double _originX, _originY, _cell = 1, _perCell = 1;

    // For corners and crossings a triangle that was near, and for corners the first one in the same place.
    private int[] _near = [], _same = [];
    private int _last, _queueHead, _queueTail, _firstCrossing;
    private Action<long>? _worked;

    private readonly List<(int From, int To, int Wall)> _sides = [];
    private readonly List<(int From, int To, int Parent)> _gaps = [];
    private readonly List<int> _left = [], _right = [], _removed = [], _chain = [], _flood = [];

    /// <summary>Points closer together than this may become one.</summary>
    public double Cell => _cell;

    /// <summary>Why the last <see cref="Build"/> returned false.</summary>
    public string? Failure { get; private set; }

    /// <summary>The loop corners in the order given, then points where sides cross, then the added points in order.</summary>
    public int PointCount { get; private set; }

    /// <summary>
    /// Starts again with these loops. Inside is what an odd number of loops enclose, and a side that is used twice separates nothing.
    /// Loops may touch, repeat a corner or cross: sides that cross get a point there.
    /// </summary>
    /// <param name="points">x, y of every corner, loop after loop. The last corner joins the first, which is not repeated.</param>
    /// <param name="loops">The first corner of each loop, then the number of corners.</param>
    /// <param name="worked">Told about the work as it is done, also while points are added later: the triangles looked at. What it throws
    /// stops the work; then only Build may follow.</param>
    public bool Build(ReadOnlySpan<double> points, ReadOnlySpan<int> loops, Action<long>? worked = null)
    {
        _worked = worked;
        _sides.Clear(); _gaps.Clear(); _flood.Clear();
        Failure = null;
        PointCount = 0;
        _cellCount = _queueHead = _queueTail = 0;
        Failure = Check(points, loops);
        if (Failure == null && points.Length > 0 && Snap(points) && Failure == null)
        {
            StartSquare();
            InsertCorners(loops);
            Failure = KeepSides(loops);
            if (Failure == null) FindInside();
        }
        if (Failure == null) return true;
        PointCount = _cellCount = 0;
        return false;
    }

    /// <summary>Where a point is, rounded to a billionth of the size of the loops. Triangles use the first of several corners in one place.</summary>
    public (double X, double Y) Point(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)PointCount, nameof(index));
        var at = 2 * (index + SquareCorners);
        return ((_originX + _grid[at]) * _cell, (_originY + _grid[at + 1]) * _cell);
    }

    /// <summary>The next triangle inside the loops that has not been taken yet, anticlockwise. Adding a point makes new ones; those it replaced are never returned.</summary>
    public bool TryTake(out int a, out int b, out int c)
    {
        var t = _queueHead;
        if (t == 0) { a = b = c = -1; return false; }
        var cells = _cells;
        _queueHead = cells[t + 7];
        if (_queueHead == 0) _queueTail = 0;
        cells[t + 3] &= ~Queued;
        _last = t;
        a = cells[t] - SquareCorners; b = cells[t + 1] - SquareCorners; c = cells[t + 2] - SquareCorners;
        return true;
    }

    /// <summary>Adds a point, found fastest near the last one added or the triangle last taken. Returns its index, or -1 when it
    /// is not inside the loops or falls on a side or point that is already there.</summary>
    public int Add(double x, double y)
    {
        if (_cellCount == 0 || PointCount >= MaxPoints) return -1;
        double gridX = Math.Round(x * _perCell) - _originX, gridY = Math.Round(y * _perCell) - _originY;
        if (!(Math.Abs(gridX) < Square && Math.Abs(gridY) < Square)) return -1;
        int column = (int)gridX, row = (int)gridY;
        var side = Locate(column, row, _last, out var place);
        _last = side & ~7;
        if (place == Place.OnPoint || (_cells[_last + 3] & Inside) == 0 || (place == Place.OnSide && (_cells[side + 4] & Kept) != 0))
            return -1;
        var point = NewPoint(column, row);
        Insert(point, side, place);
        return point - SquareCorners;
    }

    /// <summary>All triangles inside the loops, three points each, anticlockwise.</summary>
    public int[] Triangles()
    {
        var count = 0;
        for (var t = 8; t < _cellCount; t += 8) count += _cells[t + 3] & Inside;
        var result = new int[3 * count];
        for (int t = 8, at = 0; t < _cellCount; t += 8)
        {
            if ((_cells[t + 3] & Inside) == 0) continue;
            for (var corner = 0; corner < 3; corner++) result[at++] = _cells[t + corner] - SquareCorners;
        }
        return result;
    }

    private static string? Check(ReadOnlySpan<double> points, ReadOnlySpan<int> loops)
    {
        if (points.Length % 2 != 0 || loops.Length % 2 != 0) return "the loops are not complete";
        if (points.Length / 2 > MaxPoints / 2) return "the loops have too many corners";
        for (var i = 0; i < loops.Length; i += 2)
            if (loops[i] < 0 || loops[i + 1] < 0 || (long)loops[i] + loops[i + 1] > points.Length / 2) return "a loop has corners that are not there";
        foreach (var value in points)
            if (!double.IsFinite(value)) return "a corner has no finite place";
        return null;
    }

    /// <summary>Puts the corners on the grid. False when they all lie in one place.</summary>
    private bool Snap(ReadOnlySpan<double> points)
    {
        double lowX = points[0], highX = lowX, lowY = points[1], highY = lowY;
        for (var i = 2; i < points.Length; i += 2)
        {
            lowX = Math.Min(lowX, points[i]); highX = Math.Max(highX, points[i]);
            lowY = Math.Min(lowY, points[i + 1]); highY = Math.Max(highY, points[i + 1]);
        }
        var size = Math.Max(highX - lowX, highY - lowY);
        if (!double.IsFinite(size)) { Failure = "the loops are too large"; return false; }
        // A power of two, with the origin on the grid: going to the grid and back loses nothing but the rounding.
        // When all corners are in one place, the grid only has to hold that place.
        var span = size > 0 ? size : Math.Max(Math.Abs(lowX), Math.Abs(lowY)) / (1 << 23);
        _cell = Math.ScaleB(1, Math.ILogB(Math.Max(span, 1e-290)) - 29);
        _perCell = 1 / _cell;
        _originX = Math.Round((lowX + (highX - lowX) / 2) * _perCell);
        _originY = Math.Round((lowY + (highY - lowY) / 2) * _perCell);
        PointCount = points.Length / 2;
        var all = PointCount + SquareCorners;
        if (_grid.Length < 2 * all) _grid = new int[4 * all];
        if (_near.Length < all) _near = new int[2 * all];
        if (_same.Length < all) _same = new int[2 * all];
        for (var i = 0; i < points.Length; i++)
        {
            // Small loops very far away have no places on the grid.
            var place = Math.Round(points[i] * _perCell) - (i % 2 == 0 ? _originX : _originY);
            if (!(Math.Abs(place) < Square)) { Failure = "the loops are too far away for their size"; return false; }
            _grid[2 * SquareCorners + i] = (int)place;
        }
        return size > 0;
    }

    private void StartSquare()
    {
        ReadOnlySpan<int> corners = [-Square, -Square, Square, -Square, Square, Square, -Square, Square];
        corners.CopyTo(_grid);
        ReadOnlySpan<int> cells = [0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 0, Kept, Kept, 16 << 2, 0, 0, 2, 3, 0, 10 << 2, Kept, Kept, 0];
        cells.CopyTo(_cells);
        _cellCount = cells.Length;
        _last = 8;
    }

    /// <summary>
    /// Every second corner halves the steps along a loop: each new corner starts from a neighbour that is already there, and no
    /// corner gets a long fan that the next ones must flip away.
    /// </summary>
    private void InsertCorners(ReadOnlySpan<int> loops)
    {
        for (var i = 0; i < loops.Length; i += 2)
        {
            int first = loops[i] + SquareCorners, count = loops[i + 1];
            if (count == 0) continue;
            Put(first, _last);
            var step = 1;
            while (step < count) step *= 2;
            for (step /= 2; step > 0; step /= 2)
                for (var corner = step; corner < count; corner += 2 * step) Put(first + corner, _near[first + corner - step]);
        }

        void Put(int point, int near)
        {
            var side = Locate(_grid[2 * point], _grid[2 * point + 1], near, out var place);
            _same[point] = place == Place.OnPoint ? _cells[side] : point;
            if (place != Place.OnPoint) side = Insert(point, side, place);
            _near[point] = _last = side & ~7;
        }
    }

    /// <summary>Makes every side of every loop a chain of triangle sides.</summary>
    private string? KeepSides(ReadOnlySpan<int> loops)
    {
        // Ordinary loops use one turn per side. Rounded crossings could make new crossings for ever in theory, so there is an end.
        var turns = 200_000 + 50L * PointCount;
        var crossed = false;
        _firstCrossing = PointCount + SquareCorners;
        for (var i = 0; i < loops.Length; i += 2)
        {
            int first = loops[i] + SquareCorners, count = loops[i + 1];
            for (var corner = 0; corner < count; corner++)
            {
                _sides.Add((_same[first + corner], _same[first + (corner + 1 == count ? 0 : corner + 1)], Wall));
                while (_sides.Count > 0)
                {
                    var (from, to, wall) = _sides[^1];
                    _sides.RemoveAt(_sides.Count - 1);
                    while (from != to)
                    {
                        if (--turns < 0 || PointCount >= MaxPoints) { _sides.Clear(); return "the loops cross too often"; }
                        from = Advance(from, to, wall, ref crossed);
                    }
                }
            }
        }
        // Sides that were kept until a crossing split them may now be worth flipping.
        while (crossed)
        {
            crossed = false;
            _worked?.Invoke(_cellCount / 8);
            for (var t = 8; t < _cellCount; t += 8)
                for (var side = t; side < t + 3; side++)
                    if (ShouldFlip(side)) { Flip(side); crossed = true; }
        }
        return null;
    }

    /// <summary>Keeps the side from a point to the next point on the way to another. Returns where it got to; after a crossing or a
    /// small bend the rest waits in the list of sides, and it returns the end.</summary>
    private int Advance(int from, int to, int wall, ref bool crossed)
    {
        int fromX = _grid[2 * from], fromY = _grid[2 * from + 1];
        long alongX = _grid[2 * to] - fromX, alongY = _grid[2 * to + 1] - fromY;
        var side = Locate(fromX, fromY, _near[from], out _);
        _near[from] = side & ~7;

        // Turn round the point until the way is a side or leads into a triangle.
        for (var turns = 1; ; turns++)
        {
            if ((turns & 255) == 0) _worked?.Invoke(256);
            int right = _cells[Next(side)], left = _cells[Previous(side)];
            var turn = Turn(right);
            if (turn == 0 && alongX * (_grid[2 * right] - fromX) + alongY * (_grid[2 * right + 1] - fromY) > 0)
            {
                var link = (_cells[side + 4] | Kept) ^ wall;
                _cells[side + 4] = link;
                _cells[(link >> 2) + 4] = side << 2 | link & 3;
                _near[right] = side & ~7;
                return right;
            }
            if (turn < 0 && Turn(left) > 0)
            {
                if (Bend(right) || Bend(left)) return to;
                break;
            }
            side = _cells[Previous(side) + 4] >> 2;
        }

        // Collect the triangles on the way, and the sides of the hole they leave.
        _removed.Clear(); _left.Clear(); _right.Clear();
        _removed.Add(side & ~7);
        _right.Add(side);
        _left.Add(Previous(side));
        var across = Next(side);
        int end;
        while (true)
        {
            var link = _cells[across + 4];
            if ((link & Kept) != 0) { Cross(from, to, wall, across); crossed = true; return to; }
            var entry = link >> 2;
            int ahead = Next(entry), behind = Previous(entry);
            _removed.Add(entry & ~7);
            end = _cells[behind];
            if (Bend(end)) return to;
            var turn = Turn(end);
            if (turn >= 0) _left.Add(behind);
            if (turn <= 0) _right.Add(ahead);
            if (turn == 0) break;
            across = turn > 0 ? ahead : behind;
        }

        _worked?.Invoke(4 * _removed.Count);
        // Fill the hole on both sides of the way with new triangles, then move them to the places of the old ones.
        Reserve(8 * _removed.Count);
        var fresh = _cellCount;
        _left.Reverse();
        var one = Fill(_left, from);
        var other = Fill(_right, end);
        Join(one, other, Kept | wall);
        foreach (var t in _removed)
        {
            for (var corner = 0; corner < 3; corner++)
            {
                _cells[t + corner] = _cells[fresh + corner];
                var link = _cells[fresh + corner + 4];
                _cells[t + corner + 4] = link;
                _cells[(link >> 2) + 4] = t + corner << 2 | link & 3;
            }
            fresh += 8;
        }
        _cellCount -= 8 * _removed.Count;
        _near[from] = _near[end] = _removed[0];
        return end;

        long Turn(int point) => alongX * (_grid[2 * point + 1] - fromY) - alongY * (_grid[2 * point] - fromX);

        // Crossings are rounded, so sides that should meet in one pass it by a step. They go through it, or hair-thin triangles remain.
        // Between corners alone nothing is rounded any more, and nothing bends.
        bool Bend(int point)
        {
            if (PointCount + SquareCorners == _firstCrossing || Math.Max(point, Math.Max(from, to)) < _firstCrossing) return false;
            long length = alongX * alongX + alongY * alongY, turn = Turn(point);
            var reached = alongX * (_grid[2 * point] - fromX) + alongY * (_grid[2 * point + 1] - fromY);
            if (turn == 0 || reached <= 0 || reached >= length || Math.Abs((double)turn) > 1.5 * Math.Sqrt(length)) return false;
            _sides.Add((point, to, wall));
            _sides.Add((from, point, wall));
            return true;
        }
    }

    /// <summary>Two sides cross: both go through a point there instead. It is rounded to the grid, so they bend by less than one step.</summary>
    private void Cross(int from, int to, int wall, int across)
    {
        var link = _cells[across + 4];
        int start = _cells[across], stop = _cells[Next(across)];
        _cells[across + 4] = link & ~3;
        _cells[(link >> 2) + 4] &= ~3;

        int fromX = _grid[2 * from], fromY = _grid[2 * from + 1];
        Int128 before = Side(start, stop, fromX, fromY), whole = before - Side(start, stop, _grid[2 * to], _grid[2 * to + 1]);
        if (whole < 0) { before = -before; whole = -whole; }
        int x = fromX + Part(_grid[2 * to] - fromX), y = fromY + Part(_grid[2 * to + 1] - fromY);
        var side = Locate(x, y, across & ~7, out var place);
        var point = _cells[side];
        if (place != Place.OnPoint)
        {
            point = NewPoint(x, y);
            side = Insert(point, side, place);
            if (_near.Length <= point) Array.Resize(ref _near, 2 * point);
        }
        _near[point] = side & ~7;
        _sides.Add((start, point, link & Wall));
        _sides.Add((point, stop, link & Wall));
        _sides.Add((point, to, wall));
        _sides.Add((from, point, wall));

        int Part(int length) => (int)((2 * before * Math.Abs(length) + whole) / (2 * whole)) * Math.Sign(length);
    }

    /// <summary>
    /// Triangles between a straight side and a chain of old sides on its left. The chain runs from the end of the straight side back to
    /// its start. Each triangle takes the chain point whose circle holds no other, which leaves two smaller gaps. The chain may run
    /// along a side and back: links are read when they are needed, so the two new sides find each other.
    /// </summary>
    /// <returns>The straight side in its new triangle.</returns>
    private int Fill(List<int> chain, int last)
    {
        _chain.Clear();
        foreach (var side in chain) _chain.Add(_cells[side]);
        _chain.Add(last);
        var result = _cellCount;
        _gaps.Add((0, chain.Count, 0));
        while (_gaps.Count > 0)
        {
            var (low, high, parent) = _gaps[^1];
            _gaps.RemoveAt(_gaps.Count - 1);
            if (high == low + 1)
            {
                var link = _cells[chain[low] + 4];
                Join(parent, link >> 2, link & 3);
                continue;
            }
            _worked?.Invoke(high - low);
            var best = low + 1;
            for (var i = low + 2; i < high; i++)
                if (InCircle(_chain[high], _chain[low], _chain[best], _chain[i])) best = i;
            var t = _cellCount;
            _cellCount += 8;
            _cells[t] = _chain[high]; _cells[t + 1] = _chain[low]; _cells[t + 2] = _chain[best]; _cells[t + 3] = 0;
            Join(t, parent, 0);
            _gaps.Add((low, best, t + 1));
            _gaps.Add((best, high, t + 2));
        }
        return result;
    }

    /// <summary>Crossing a wall changes inside to outside. Then every triangle inside waits to be taken.</summary>
    private void FindInside()
    {
        const int seen = 4;
        var start = 8;
        while (_cells[start] >= SquareCorners && _cells[start + 1] >= SquareCorners && _cells[start + 2] >= SquareCorners) start += 8;
        _cells[start + 3] = seen;
        _flood.Add(start);
        while (_flood.Count > 0)
        {
            var t = _flood[^1];
            _flood.RemoveAt(_flood.Count - 1);
            for (var side = t; side < t + 3; side++)
            {
                var link = _cells[side + 4];
                var other = (link >> 2) & ~7;
                if (other == 0 || _cells[other + 3] != 0) continue;
                _cells[other + 3] = _cells[t + 3] ^ ((link & Wall) != 0 ? Inside : 0);
                _flood.Add(other);
            }
        }
        for (var t = 8; t < _cellCount; t += 8)
        {
            _cells[t + 3] &= Inside;
            Queue(_cells, t);
        }
    }

    /// <summary>Splits the triangle, or the two beside the side, and flips until the circles are empty again. Returns a side that starts at the point.</summary>
    private int Insert(int point, int side, Place place)
    {
        Reserve(16);
        var cells = _cells;
        int t = side & ~7, n = _cellCount, m = n + 8;
        _cellCount += 16;
        int ahead = Next(side), behind = Previous(side);
        int a = cells[side], b = cells[ahead], c = cells[behind];
        int linkAb = cells[side + 4], linkBc = cells[ahead + 4], linkCa = cells[behind + 4];
        if (place == Place.Within)
        {
            Write(cells, t, point, a, b, linkAb);
            Write(cells, n, point, b, c, linkBc);
            Write(cells, m, point, c, a, linkCa);
            cells[n + 3] = cells[m + 3] = cells[t + 3] & Inside;
            Join(t + 2, n, 0); Join(n + 2, m, 0); Join(m + 2, t, 0);
        }
        else
        {
            var twin = linkAb >> 2;
            var u = twin & ~7;
            int twinAhead = Next(twin), twinBehind = Previous(twin), d = cells[twinBehind];
            int linkAd = cells[twinAhead + 4], linkDb = cells[twinBehind + 4];
            Write(cells, t, point, b, c, linkBc);
            Write(cells, n, point, c, a, linkCa);
            Write(cells, u, point, a, d, linkAd);
            Write(cells, m, point, d, b, linkDb);
            cells[n + 3] = cells[t + 3] & Inside;
            cells[m + 3] = cells[u + 3] & Inside;
            Join(t + 2, n, 0); Join(n + 2, u, linkAb & 3); Join(u + 2, m, 0); Join(m + 2, t, linkAb & 3);
            Queue(cells, u);
        }
        Queue(cells, t); Queue(cells, n); Queue(cells, m);

        // Once round the point. A flip brings a new side into view from the same triangle.
        var first = cells[t + 1]; var sides = 0;
        do
        {
            while (ShouldFlip(t + 1)) Flip(t + 1);
            t = (cells[t + 6] >> 2) & ~7; sides++;
        }
        while (cells[t + 1] != first);
        _worked?.Invoke(4 * sides);
        _last = t;
        return t;
    }

    /// <summary>A triangle that starts at a new point. The side across from the point keeps its neighbour.</summary>
    private static void Write(int[] cells, int t, int point, int a, int b, int link)
    {
        cells[t] = point; cells[t + 1] = a; cells[t + 2] = b;
        cells[t + 5] = link;
        cells[(link >> 2) + 4] = t + 1 << 2 | link & 3;
    }

    private bool ShouldFlip(int side)
    {
        var cells = _cells;
        var link = cells[side + 4];
        return (link & Kept) == 0 && InCircle(cells[Previous(side)], cells[side], cells[Next(side)], cells[Previous(link >> 2)]);
    }

    /// <summary>Turns the side between two triangles to their other two corners. The first keeps its corner across from the side first.</summary>
    private void Flip(int side)
    {
        var cells = _cells;
        var twin = cells[side + 4] >> 2;
        int t = side & ~7, u = twin & ~7;
        int ahead = Next(side), behind = Previous(side), twinAhead = Next(twin), twinBehind = Previous(twin);
        int a = cells[side], b = cells[ahead], p = cells[behind], d = cells[twinBehind];
        int linkBp = cells[ahead + 4], linkPa = cells[behind + 4], linkAd = cells[twinAhead + 4], linkDb = cells[twinBehind + 4];
        cells[t] = p; cells[t + 1] = a; cells[t + 2] = d;
        cells[u] = p; cells[u + 1] = d; cells[u + 2] = b;
        cells[t + 4] = linkPa; cells[(linkPa >> 2) + 4] = t << 2 | linkPa & 3;
        cells[t + 5] = linkAd; cells[(linkAd >> 2) + 4] = t + 1 << 2 | linkAd & 3;
        cells[t + 6] = u << 2; cells[u + 4] = t + 2 << 2;
        cells[u + 5] = linkDb; cells[(linkDb >> 2) + 4] = u + 1 << 2 | linkDb & 3;
        cells[u + 6] = linkBp; cells[(linkBp >> 2) + 4] = u + 2 << 2 | linkBp & 3;
        Queue(cells, t); Queue(cells, u);
    }

    /// <summary>First in, first out: refining goes over the whole face evenly. A changed triangle that still waits keeps its place.</summary>
    private void Queue(int[] cells, int t)
    {
        if (cells[t + 3] != Inside) return;
        cells[t + 3] = Inside | Queued;
        cells[t + 7] = 0;
        if (_queueTail == 0) _queueHead = t; else cells[_queueTail + 7] = t;
        _queueTail = t;
    }

    /// <summary>Walks to a place inside the square. Returns a side of the triangle there: the one it lies on, or the one that starts at it.</summary>
    private int Locate(int x, int y, int t, out Place place)
    {
        var cells = _cells;
        var side = t;
        for (var steps = 0; steps < 64 + _cellCount / 8; steps++)
        {
            int ahead = Next(side), behind = Previous(side);
            // Kept sides could send the walk round in circles; an irregular choice gets it out.
            if (steps > 64 && (steps * 0x9E3779B9L & 0x10000) != 0 && Side(cells[behind], cells[side], x, y) < 0)
            {
                side = cells[behind + 4] >> 2;
                continue;
            }
            var turnAhead = Side(cells[ahead], cells[behind], x, y);
            if (turnAhead < 0) { side = cells[ahead + 4] >> 2; continue; }
            var turnBehind = Side(cells[behind], cells[side], x, y);
            if (turnBehind < 0) { side = cells[behind + 4] >> 2; continue; }
            var turn = Side(cells[side], cells[ahead], x, y);
            if (turn < 0) { side = cells[side + 4] >> 2; continue; }
            _worked?.Invoke(steps);
            return Found(side, turn, turnAhead, turnBehind, out place);
        }
        _worked?.Invoke(_cellCount / 8);
        for (side = 8; ; side += 8)
        {
            long turn = Side(cells[side], cells[side + 1], x, y), ahead = Side(cells[side + 1], cells[side + 2], x, y),
                behind = Side(cells[side + 2], cells[side], x, y);
            if (turn >= 0 && ahead >= 0 && behind >= 0) return Found(side, turn, ahead, behind, out place);
        }

        static int Found(int side, long turn, long ahead, long behind, out Place place)
        {
            if (turn != 0 && ahead != 0 && behind != 0) { place = Place.Within; return side; }
            place = (turn == 0 ? 1 : 0) + (ahead == 0 ? 1 : 0) + (behind == 0 ? 1 : 0) == 1 ? Place.OnSide : Place.OnPoint;
            if (place == Place.OnSide) return turn == 0 ? side : ahead == 0 ? Next(side) : Previous(side);
            return turn != 0 ? Previous(side) : ahead == 0 ? Next(side) : side;
        }
    }

    private int NewPoint(int x, int y)
    {
        var point = PointCount++ + SquareCorners;
        if (_grid.Length < 2 * point + 2) Array.Resize(ref _grid, 4 * point);
        _grid[2 * point] = x; _grid[2 * point + 1] = y;
        return point;
    }

    private void Reserve(int more)
    {
        if (_cells.Length < _cellCount + more) Array.Resize(ref _cells, 2 * (_cellCount + more));
    }

    private void Join(int side, int other, int flags)
    {
        _cells[side + 4] = other << 2 | flags;
        _cells[other + 4] = side << 2 | flags;
    }

    private static int Next(int side) => (side & 3) == 2 ? side - 2 : side + 1;
    private static int Previous(int side) => (side & 3) == 0 ? side + 2 : side - 1;

    /// <summary>Above zero when the place is left of the line from a to b, zero when it is on it.</summary>
    private long Side(int a, int b, int x, int y)
    {
        var grid = _grid;
        int ax = grid[2 * a], ay = grid[2 * a + 1];
        return (long)(grid[2 * b] - ax) * (y - ay) - (long)(grid[2 * b + 1] - ay) * (x - ax);
    }

    /// <summary>Whether d lies inside the circle through p, a and b, which are anticlockwise. On the circle is not inside.</summary>
    private bool InCircle(int p, int a, int b, int d)
    {
        var grid = _grid;
        int px = grid[2 * p], py = grid[2 * p + 1];
        long ax = grid[2 * a] - px, ay = grid[2 * a + 1] - py, bx = grid[2 * b] - px, by = grid[2 * b + 1] - py;
        long dx = grid[2 * d] - px, dy = grid[2 * d + 1] - py;
        long squareA = ax * ax + ay * ay, squareB = bx * bx + by * by, squareD = dx * dx + dy * dy;
        long crossBd = bx * dy - by * dx, crossDa = dx * ay - dy * ax, crossAb = ax * by - ay * bx;
        double partA = (double)squareA * crossBd, partB = (double)squareB * crossDa, partD = (double)squareD * crossAb;
        var sum = partA + partB + partD;
        // Each part is off by less than four roundings and the sums by two more: 6 * 2^-53 of the sizes together.
        var doubt = 1e-15 * (Math.Abs(partA) + Math.Abs(partB) + Math.Abs(partD));
        if (sum < -doubt) return true;
        if (sum > doubt) return false;
        return (Int128)squareA * crossBd + (Int128)squareB * crossDa + (Int128)squareD * crossAb < 0;
    }
}
