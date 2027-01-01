using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Rhino.Services;
using Rhino.Geometry;

namespace M2DPlus.Rhino.Experimental.IntervalVisibility;

/// <summary>Per scene-cache or worker, shared across revisions. Only managed, immutable world coordinates.</summary>
internal sealed class DrawingGeometry
{
    internal const long Reservation = 192L << 20; // 152 MiB geometry, 8 MiB counts plus two 16 MiB cell generations
    internal readonly record struct Key(string Source, string Definition, Transform Placement, double Tolerance, double Mesh);
    internal sealed record Face(Point3d[] Points, int[] Indices, int LocalFace);
    internal sealed record Body(Face[] Faces, int Count, long Bytes, bool Valid, Transform View, BoundingBox Bounds);
    private readonly Dictionary<Key, Body> _bodies = [];
    // A refused fine mesh can dominate every subsequent edit. Only retain proven
    // lower bounds, never an extrapolated sample or a transient memory failure.
    private readonly Dictionary<Key, (long Value, bool Complete)> _minimum = [];
    private long _countBytes;
    internal void RecordCount(Key key, long count, bool complete = true)
    {
        lock (_bodies)
        {
            if (_retired) return;
            if (_minimum.TryGetValue(key, out var known)) { _minimum[key] = (Math.Max(known.Value, count), known.Complete || complete); return; }
            var size = 768L + 2L * (key.Source.Length + key.Definition.Length);
            if (_countBytes + size > 8L << 20) return;
            _countBytes += size;
            _minimum.Add(key, (count, complete));
        }
    }

    internal bool Exceeds(IReadOnlyList<VisibilityInput> inputs, double tolerance, double mesh, long budget, int sampleStep = 0)
    {
        long count = 0, sample = 0;
        int sampleCount = sampleStep > 0 ? inputs.Count / sampleStep : 0;
        lock (_bodies)
            for (int i = 0; i < inputs.Count; i++)
            {
                if (Identify(inputs[i], tolerance, mesh) is not { } key) continue;
                var minimum = _minimum.GetValueOrDefault(key).Value;
                count += minimum;
                if (sampleCount > 0 && (i + 1) % sampleStep == 0) sample += minimum;
            }
        // Apply the same sample rule as ProjectionBatch, including remainder inputs.
        // Never persist this extrapolation as the true triangle count.
        if (sampleCount > 0) count = Math.Max(count, checked(sample * inputs.Count) / sampleCount);
        return Core.Experimental.RasterVisibility.RasterPolicy.MeshBytes(count) > budget;
    }

    // An edit can remove the last count that proved a fine mesh too large. Probe
    // only missing bodies, one at a time, before sacrificing the coarse cache.
    internal bool CanProveRefusal(IReadOnlyList<VisibilityInput> inputs, double tolerance, double mesh,
        long budget, int step, Func<VisibilityInput, long> census)
    {
        long total = 0;
        var missing = new List<VisibilityInput>();
        lock (_bodies)
        {
            if (!_bodies.Keys.Any(k => k.Mesh > mesh)) return false;
            foreach (var input in inputs)
            {
                if (Identify(input, tolerance, mesh) is not { } key) continue;
                if (_minimum.TryGetValue(key, out var count) && count.Complete) total += count.Value;
                else missing.Add(input);
            }
        }
        foreach (var input in missing)
        {
            total += census(input);
            if (Core.Experimental.RasterVisibility.RasterPolicy.MeshBytes(total) > budget) return true;
        }
        return Exceeds(inputs, tolerance, mesh, budget, step);
    }

    private long _bytes;
    internal long Available { get { lock (_bodies) return _retired ? 0 : (152L << 20) - _bytes; } }
    private volatile bool _retired;
    internal bool Retired => _retired;
    private IntervalEngine.CellCache _cells = new();
    internal IntervalEngine.CellCache? Cells { get { lock (_bodies) return _retired ? null : _cells; } }
    internal long Hits => Interlocked.Read(ref _hits);
    private long _hits;

    internal static Key? Identify(VisibilityInput input, double tolerance, double mesh) =>
        input.Geometry is (Brep or Mesh) && ReferenceEquals(input.Geometry, input.Source.Geometry) &&
        input.Source is { DefinitionKey: { Length: > 0 } content, Placement: { } placement }
            ? new(input.Source.Identity, content, placement, tolerance, mesh) : null;

    internal Body? Find(Key key)
    {
        lock (_bodies)
        {
            if (!_bodies.TryGetValue(key, out var body)) return null;
            _hits++;
            return body;
        }
    }

    internal void Remember(Key key, Body body)
    {
        lock (_bodies)
        {
            if (_retired || _bodies.ContainsKey(key) || _bytes + body.Bytes > 152L << 20) return;
            _bodies.Add(key, body);
            _bytes += body.Bytes;
        }
    }

    // Drop obsolete versions under pressure, before this solve borrows any buffers.
    internal void Trim(IReadOnlyList<VisibilityInput> inputs, double tolerance, double mesh)
    {
        lock (_bodies)
        {
            if (_bytes < 128L << 20 && _countBytes < 7L << 20) return;
            var active = new HashSet<Key>();
            foreach (var input in inputs)
                if (Identify(input, tolerance, mesh) is { } key) active.Add(key);
            foreach (var key in _bodies.Keys.ToArray())
                if (!active.Contains(key with { Mesh = mesh })) { _bytes -= _bodies[key].Bytes; _bodies.Remove(key); }
            if (_countBytes >= 7L << 20) { _minimum.Clear(); _countBytes = 0; }
        }
    }

    internal void Clear()
    {
        lock (_bodies)
        {
            _bodies.Clear();
            _bytes = 0;
            _cells.Clear();
            _cells = new();
        }
    }

    internal void Retire()
    {
        lock (_bodies)
        {
            _retired = true;
            _minimum.Clear();
            Clear();
        }
    }
}
