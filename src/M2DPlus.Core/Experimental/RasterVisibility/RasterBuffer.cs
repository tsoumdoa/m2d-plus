namespace M2DPlus.Core.Experimental.RasterVisibility;

/// <summary>Depth-ordered triangle bins and exact projected ray tests. Visibility remains tessellation-limited.</summary>
public sealed class RasterBuffer
{
    public readonly record struct Vertex(double X, double Y, double Z);
    public readonly record struct Triangle(Vertex A, Vertex B, Vertex C, int Face)
    {
        public double Area => (B.X - A.X) * (C.Y - A.Y) - (B.Y - A.Y) * (C.X - A.X);
        public bool Degenerate
        {
            get
            {
                static double EdgeSquared(Vertex a, Vertex b) => (b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y);
                var scale = Math.Max(EdgeSquared(A, B), Math.Max(EdgeSquared(A, C), EdgeSquared(B, C)));
                return Math.Abs(Area) <= 1e-12 * scale;
            }
        }
        public double Dx => ((B.Z - A.Z) * (C.Y - A.Y) - (C.Z - A.Z) * (B.Y - A.Y)) / Area;
        public double Dy => ((B.X - A.X) * (C.Z - A.Z) - (C.X - A.X) * (B.Z - A.Z)) / Area;
        public double Depth(double x, double y) => A.Z + Dx * (x - A.X) + Dy * (y - A.Y);
    }
    private const int Tile = 32;
    public long EstimatedBytes { get; private set; }
    public int Width { get; }
    public int Height { get; }
    public double Pixel { get; }
    public double MinX { get; }
    public double MinY { get; }
    /// <summary>Retained index/hint array bytes, excluding triangles; formerly image bytes.</summary>
    public long Bytes => (long)_offsets.Length * sizeof(int) + (long)_members.Length * sizeof(int) + (long)_maxZ.Length * 8 + (long)_cellMaxZ.Length * 8 + (long)(_pixelHints?.Length ?? 0) * 4;
    private readonly Triangle[] _triangles;
    private readonly double[] _maxZ;
    private readonly int[] _offsets;
    private readonly int[] _members;
    private readonly int _tilesX;
    private readonly double[] _cellMaxZ;
    private bool _ordered;
    private readonly int[]? _pixelHints;

    // Clamp the requested long dimension to the image ceiling and remaining projection memory.
    public RasterBuffer(double minX, double minY, double spanX, double spanY, int resolution, Triangle[] triangles, int threads, bool orderTriangles, bool allowPixelHints, long budgetBytes = long.MaxValue, CancellationToken token = default)
    {
        if (!double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(spanX) || !double.IsFinite(spanY) || spanX <= 0 || spanY <= 0 || resolution < 1 || threads < 1)
            throw new ArgumentOutOfRangeException(nameof(spanX));
        var available = Math.Min(512L * 1024 * 1024, budgetBytes - RasterPolicy.MeshBytes(triangles.Length) - 16 * RasterPolicy.MiB);
        if (available < 1024 * 1024) throw new NotSupportedException("raster memory admission: insufficient room for triangles and image");
        var scale = Math.Min(resolution / Math.Max(spanX, spanY), Math.Sqrt((available / 12d) / (spanX * spanY)));
        Width = Math.Max(1, (int)Math.Floor(spanX * scale)); Height = Math.Max(1, (int)Math.Floor(spanY * scale));
        Pixel = Math.Max(spanX / Width, spanY / Height); MinX = minX; MinY = minY;
        _triangles = triangles;
        var nx = (Width + Tile - 1) / Tile; var ny = (Height + Tile - 1) / Tile;
        _tilesX = nx;
        var offsetsLength = checked(nx * ny + 1);
        var hintBytes = allowPixelHints && RasterPolicy.UsePixelHints(triangles.Length, Width, Height) ? (long)Width * Height * 12 : 0;
        var fixedBytes = checked(RasterPolicy.MeshBytes(triangles.Length) + (long)offsetsLength * 8 + (long)(nx * ny) * 8 + (long)triangles.Length * 8 + hintBytes);
        if (fixedBytes > budgetBytes) throw new NotSupportedException("raster memory admission: triangle bins exceed budget");
        _offsets = new int[offsetsLength];
        _maxZ = new double[triangles.Length];
        _cellMaxZ = new double[nx * ny]; Array.Fill(_cellMaxZ, double.NegativeInfinity);
        // Keep the original 12-byte image admission scale above: Pixel determines
        // sampling and must not change just because the depth/front-ID hint is gone.
        // Tile membership is also unchanged, including its pixel-floor boundary rules.
        (int Left, int Right, int Bottom, int Top) Bins(int i)
        {
            var t = triangles[i]; if (t.Degenerate) return (1, 0, 1, 0);
            var left = Math.Max(0, (int)Math.Floor((Math.Min(t.A.X, Math.Min(t.B.X, t.C.X)) - minX) / Pixel));
            var right = Math.Min(Width - 1, (int)Math.Floor((Math.Max(t.A.X, Math.Max(t.B.X, t.C.X)) - minX) / Pixel));
            var bottom = Math.Max(0, (int)Math.Floor((Math.Min(t.A.Y, Math.Min(t.B.Y, t.C.Y)) - minY) / Pixel));
            var top = Math.Min(Height - 1, (int)Math.Floor((Math.Max(t.A.Y, Math.Max(t.B.Y, t.C.Y)) - minY) / Pixel));
            return left > right || bottom > top ? (1, 0, 1, 0) : (left / Tile, right / Tile, bottom / Tile, top / Tile);
        }
        long entries = 0;
        for (var i = 0; i < triangles.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var t = triangles[i]; _maxZ[i] = Math.Max(t.A.Z, Math.Max(t.B.Z, t.C.Z));
            var range = Bins(i);
            for (var y = range.Bottom; y <= range.Top; y++)
                for (var x = range.Left; x <= range.Right; x++)
                {
                    entries++;
                    if (fixedBytes + entries * 4 > budgetBytes || entries > int.MaxValue)
                        throw new NotSupportedException("raster memory admission: triangle bins exceed budget");
                    _offsets[y * nx + x + 1]++;
                }
        }
        for (var i = 1; i < _offsets.Length; i++) _offsets[i] = checked(_offsets[i] + _offsets[i - 1]);
        _members = new int[(int)entries];
        var cursor = (int[])_offsets.Clone();
        for (var i = 0; i < triangles.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var range = Bins(i);
            var maxZ = _maxZ[i];
            for (var y = range.Bottom; y <= range.Top; y++)
                for (var x = range.Left; x <= range.Right; x++)
                {
                    var bin = y * nx + x;
                    _members[cursor[bin]++] = i;
                    if (maxZ > _cellMaxZ[bin]) _cellMaxZ[bin] = maxZ;
                }
        }
        // Include the temporary fill cursor, not just the retained arrays.
        EstimatedBytes = checked(fixedBytes + entries * 4);
        if (hintBytes > 0) _pixelHints = BuildPixelHints(threads, token);
        if (orderTriangles) Order(threads, token);
    }
    /// <summary>Optional traversal optimization. Complete before concurrent queries.
    /// A no-op when pixel hints exist: their fallback retains original member order.</summary>
    public void Order(int threads, CancellationToken token = default)
    {
        if (threads < 1) throw new ArgumentOutOfRangeException(nameof(threads));
        token.ThrowIfCancellationRequested();
        if (_ordered || _pixelHints is not null) return;
        var comparer = Comparer<int>.Create((a, b) =>
        {
            var order = _maxZ[b].CompareTo(_maxZ[a]);
            return order != 0 ? order : a.CompareTo(b);
        });
        Parallel.For(0, _cellMaxZ.Length, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = token }, bin =>
            Array.Sort(_members, _offsets[bin], _offsets[bin + 1] - _offsets[bin], comparer));
        _ordered = true;
    }
    private int[] BuildPixelHints(int threads, CancellationToken token)
    {
        var depth = new double[checked(Width * Height)]; Array.Fill(depth, double.NegativeInfinity);
        var ids = new int[depth.Length]; Array.Fill(ids, -1);
        Parallel.For(0, _cellMaxZ.Length, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = token }, bin =>
        {
            var tileX = bin % _tilesX * Tile; var tileY = bin / _tilesX * Tile;
            for (var member = _offsets[bin]; member < _offsets[bin + 1]; member++)
            {
                token.ThrowIfCancellationRequested();
                var id = _members[member]; var t = _triangles[id]; var area = t.Area; var dx = t.Dx; var dy = t.Dy;
                var left = Math.Max(tileX, (int)Math.Floor((Math.Min(t.A.X, Math.Min(t.B.X, t.C.X)) - MinX) / Pixel));
                var right = Math.Min(Math.Min(Width, tileX + Tile) - 1, (int)Math.Floor((Math.Max(t.A.X, Math.Max(t.B.X, t.C.X)) - MinX) / Pixel));
                var bottom = Math.Max(tileY, (int)Math.Floor((Math.Min(t.A.Y, Math.Min(t.B.Y, t.C.Y)) - MinY) / Pixel));
                var top = Math.Min(Math.Min(Height, tileY + Tile) - 1, (int)Math.Floor((Math.Max(t.A.Y, Math.Max(t.B.Y, t.C.Y)) - MinY) / Pixel));
                for (var y = bottom; y <= top; y++)
                {
                    token.ThrowIfCancellationRequested(); var py = MinY + (y + .5) * Pixel;
                    for (var x = left; x <= right; x++)
                    {
                        var px = MinX + (x + .5) * Pixel;
                        var u = ((t.B.X - px) * (t.C.Y - py) - (t.B.Y - py) * (t.C.X - px)) / area;
                        var v = ((t.C.X - px) * (t.A.Y - py) - (t.C.Y - py) * (t.A.X - px)) / area;
                        if (u < -1e-10 || v < -1e-10 || u + v > 1 + 1e-10) continue;
                        var z = t.A.Z + dx * (px - t.A.X) + dy * (py - t.A.Y); var slot = y * Width + x;
                        if (z > depth[slot]) { depth[slot] = z; ids[slot] = id; }
                    }
                }
            }
        });
        // Depth was only needed to build the ID hint. Do not retain it.
        return ids;
    }
    private bool HintedVisible(Vertex point, int x, int y, int bin, double limit, CancellationToken token)
    {
        bool Occludes(int id)
        {
            if (_maxZ[id] <= limit) return false;
            var t = _triangles[id]; var area = t.Area;
            var u = ((t.B.X - point.X) * (t.C.Y - point.Y) - (t.B.Y - point.Y) * (t.C.X - point.X)) / area;
            var v = ((t.C.X - point.X) * (t.A.Y - point.Y) - (t.C.Y - point.Y) * (t.A.X - point.X)) / area;
            return u >= -1e-10 && v >= -1e-10 && u + v <= 1 + 1e-10 && t.Depth(point.X, point.Y) > limit;
        }
        var front = _pixelHints![y * Width + x];
        if (front >= 0 && Occludes(front)) return false;
        var start = _offsets[bin];
        for (var i = start; i < _offsets[bin + 1]; i++)
        {
            if (((i - start) & 4095) == 4095) token.ThrowIfCancellationRequested();
            var id = _members[i]; if (id != front && Occludes(id)) return false;
        }
        return true;
    }
    public bool Visible(Vertex point, double bias, CancellationToken token = default)
    {
        var x = (int)Math.Floor((point.X - MinX) / Pixel); var y = (int)Math.Floor((point.Y - MinY) / Pixel);
        if (x < 0 || y < 0 || x >= Width || y >= Height) return true;
        // Any triangle may occlude, regardless of its face ID. Ordering is only
        // a search optimization: use the original arithmetic and coverage test.
        var limit = point.Z + bias;
        var bin = y / Tile * _tilesX + x / Tile;
        token.ThrowIfCancellationRequested();
        if (_cellMaxZ[bin] <= limit) return true;
        if (_pixelHints is not null) return HintedVisible(point, x, y, bin, limit, token);
        var ordered = _ordered;
        var start = _offsets[bin];
        for (var i = start; i < _offsets[bin + 1]; i++)
        {
            if (((i - start) & 4095) == 4095) token.ThrowIfCancellationRequested();
            var id = _members[i];
            // Same rejection in either traversal mode. Only an ordered bin may
            // reject its complete remaining tail.
            if (_maxZ[id] <= limit) { if (ordered) break; else continue; }
            var t = _triangles[id];
            var area = t.Area;
            var u = ((t.B.X - point.X) * (t.C.Y - point.Y) - (t.B.Y - point.Y) * (t.C.X - point.X)) / area;
            var v = ((t.C.X - point.X) * (t.A.Y - point.Y) - (t.C.Y - point.Y) * (t.A.X - point.X)) / area;
            if (u >= -1e-10 && v >= -1e-10 && u + v <= 1 + 1e-10 && t.Depth(point.X, point.Y) > limit) return false;
        }
        return true;
    }
}
