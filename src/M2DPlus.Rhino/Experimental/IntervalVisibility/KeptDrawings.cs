using M2DPlus.Core.Experimental.IntervalVisibility;

namespace M2DPlus.Rhino.Experimental.IntervalVisibility;

/// <summary>What M2D+ keeps from one drawing to the next: each view as it was last drawn, and the shapes of its objects, which all views share.
/// Plain numbers only. When it gets too much, the views that were not used for longest go first.</summary>
internal sealed class KeptDrawings
{
    private sealed record Entry(Guid Component, KeptDrawing Drawing, Dictionary<ShapeReader.Key, ShapeReader.Known> Shapes)
    { internal long Bytes { get; } = Drawing.Bytes + Shapes.Values.Sum(s => s.Shape.Bytes); }

    /// <summary>A 32nd of the memory this process may have.</summary>
    private static readonly long Most = Math.Max(256L << 20, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 32);
    private readonly List<Entry> _entries = []; // the one used last is the last
    /// <summary>How many triangles each shape takes. Known even of those that did not fit, so that the next try can give up at once.</summary>
    private readonly Dictionary<ShapeReader.Key, long> _triangles = [];

    internal long Bytes { get { lock (_entries) return _entries.Sum(e => e.Bytes); } }
    internal int Views { get { lock (_entries) return _entries.Count; } }

    internal ShapeReader.Known? Shape(ShapeReader.Key key)
    {
        lock (_entries) { for (var i = _entries.Count - 1; i >= 0; i--) if (_entries[i].Shapes.TryGetValue(key, out var known)) return known; return null; }
    }

    internal void Count(ShapeReader.Key key, long triangles) { lock (_entries) { if (_triangles.Count > 100_000) _triangles.Clear(); _triangles[key] = triangles; } }
    internal long Triangles(IEnumerable<ShapeReader.Key> keys) { lock (_entries) return keys.Sum(k => _triangles.GetValueOrDefault(k)); }

    /// <summary>The last drawing that a component made of a view.</summary>
    internal KeptDrawing? Before(Guid component, DrawnView view) { lock (_entries) return _entries.Find(e => e.Component == component && e.Drawing.View == view)?.Drawing; }

    internal void Keep(Guid component, KeptDrawing drawing, Dictionary<ShapeReader.Key, ShapeReader.Known> shapes)
    {
        lock (_entries)
        {
            _entries.RemoveAll(e => e.Component == component && e.Drawing.View == drawing.View); if (drawing.Objects.Count == 0) return;
            _entries.Add(new(component, drawing, shapes));
            var bytes = _entries.Sum(e => e.Bytes); while (bytes > Most && _entries.Count > 1) { bytes -= _entries[0].Bytes; _entries.RemoveAt(0); }
        }
    }

    /// <summary>To free memory. The counts are small and stay.</summary>
    internal void Clear() { lock (_entries) _entries.Clear(); }

    /// <summary>When a component goes.</summary>
    internal void Forget(Guid component) { lock (_entries) _entries.RemoveAll(e => e.Component == component); }
}
