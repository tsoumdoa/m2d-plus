using System.Security.Cryptography;
using System.Text;
using System.Collections.ObjectModel;
using M2DPlus.Core;
using Rhino.Geometry;

namespace M2DPlus.Rhino.Services;

/// <summary>SHA-256 over a stream of typed, length-prefixed fields: a cache identity without building one huge string.</summary>
internal sealed class SceneHash : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    // Handed on when full: a call for every field would cost more than the hash itself.
    private readonly byte[] _buffer = new byte[4096];
    private int _used;
    private Span<byte> Next(int bytes)
    {
        if (_used + bytes > _buffer.Length) Flush();
        _used += bytes;
        return _buffer.AsSpan(_used - bytes, bytes);
    }
    private void Flush() { _hash.AppendData(_buffer, 0, _used); _used = 0; }
    public void Add(string? text)
    {
        text ??= "\0null";
        Add(text.Length);
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes <= _buffer.Length) Encoding.UTF8.GetBytes(text, Next(bytes));
        else { Flush(); _hash.AppendData(Encoding.UTF8.GetBytes(text)); }
    }
    public void Add(int value) => BitConverter.TryWriteBytes(Next(4), value);
    public void Add(bool value) => Add(value ? 1 : 0);
    public void Add(double value) => BitConverter.TryWriteBytes(Next(8), value);
    public void Add(int[] values) { Add(values.Length); foreach (var v in values) Add(v); }
    public void Add(Guid[] values) { Add(values.Length); foreach (var v in values) v.TryWriteBytes(Next(16)); }
    public void Add(Transform[] chain)
    {
        Add(chain.Length);
        foreach (var t in chain) for (var r = 0; r < 4; r++) for (var c = 0; c < 4; c++) Add(t[r, c]);
    }
    public string Finish() { Flush(); return Convert.ToHexString(_hash.GetHashAndReset()); }
    public void Dispose() => _hash.Dispose();
}

internal sealed class OwnedGeometry : IDisposable
{
    private readonly GeometryBase _geometry;
    private readonly object _sync = new();
    internal long Bytes { get; }
    internal string? Conversion { get; }
    internal long BrepFaces { get; }
    internal long CurvedBrepFaces { get; }
    internal long CurvedBrepEdges { get; }
    internal long MeshTriangles { get; }
    /// <summary>Encloses the whole shape. Rhino's tight boxes do not: on curved surfaces they can be several percent small.</summary>
    internal BoundingBox Enclosure { get; }
    /// <param name="enclosure">The box measured at capture, for a transported copy: archiving can change it, and the reuse key was built from the original.</param>
    internal OwnedGeometry(GeometryBase geometry, string? conversion, BoundingBox? enclosure = null)
    {
        _geometry = geometry; Conversion = conversion; Bytes = (long)geometry.MemoryEstimate(); Enclosure = enclosure ?? geometry.GetBoundingBox(false);
        BrepFaces = geometry is Brep brep ? brep.Faces.Count : 0;
        if (geometry is Brep curved)
        {
            CurvedBrepFaces = curved.Faces.LongCount(f => !f.IsPlanar());
            if (CurvedBrepFaces > 0) CurvedBrepEdges = curved.Edges.Count;
        }
        MeshTriangles = geometry is Mesh mesh ? mesh.Faces.TriangleCount + 2L * mesh.Faces.QuadCount : 0;
    }
    internal GeometryBase Copy()
    {
        lock (_sync)
        {
            var copy = _geometry.Duplicate();
            try { copy.EnsurePrivateCopy(); return copy; }
            catch { copy.Dispose(); throw; }
        }
    }
    /// <summary>Looks at the geometry itself, one thread at a time. It must not be changed or kept.</summary>
    internal T Read<T>(Func<GeometryBase, T> read) { lock (_sync) return read(_geometry); }
    /// <summary>The boxes of the shape where it was placed. An edit moves few of them, and measuring all again costs more than reading the document.</summary>
    private readonly Dictionary<Transform, BoundingBox> _tight = new(), _loose = new();
    private const int MaximumPlacements = 16384;
    private BoundingBox Kept(Dictionary<Transform, BoundingBox> boxes, Transform placement, Func<BoundingBox> measure)
    {
        lock (_sync)
        {
            if (boxes.TryGetValue(placement, out var box)) return box;
            if (boxes.Count >= MaximumPlacements) boxes.Clear();
            return boxes[placement] = measure();
        }
    }
    internal BoundingBox Bounds(Transform placement) => Kept(_tight, placement, () => _geometry.GetBoundingBox(placement));
    /// <param name="measure">Places a copy and takes its box: what section classification reads from the prepared leaf.</param>
    internal BoundingBox LooseBounds(Transform placement, Func<BoundingBox> measure) => Kept(_loose, placement, measure);
    public void Dispose() => _geometry.Dispose();
}

internal sealed record SceneLeaf(string Identity, string Key, int[] Path,
    Transform[] Chain, LeaseEntry<OwnedGeometry>.Lease Geometry, SourceSection Section)
{
    internal int SourceItem { get; init; }
    /// <summary>World box of the definition's enclosing box: contains the placed source and its tight frame box.</summary>
    internal BoundingBox Enclosure => Geometry.Value.Enclosure is { IsValid: true } box ? new(box.GetCorners(), PreparedScene.Combined(Chain)) : BoundingBox.Unset;
}
internal sealed record PreparedLeaf(string Identity, int[] Path, GeometryBase Geometry)
{
    internal int SourceItem { get; init; }
    internal SourceSection Section { get; init; } = SourceSection.Plain;
    /// <summary>Definition-local shape for work shared between congruent instances; null under a non-similar transform.</summary>
    internal Sections.SectionCanonical? Canonical { get; init; }
    /// <summary>Definition-local to world, when <see cref="Canonical"/> is set: places work done once on the definition.</summary>
    internal Transform? Placement { get; init; }
    /// <summary>The cache key of the definition (stable identity and content fingerprint), and the cache for work kept under it.</summary>
    internal string? DefinitionKey { get; init; }
    /// <summary>Set by preparation, so the solve culls on exactly the box its key was built from.</summary>
    internal BoundingBox? Enclosure { get; init; }
}

/// <summary>Owns definition-local leases and lazily prepared world copies. Access serialized by the global scheduler.</summary>
public sealed class PreparedScene : IDisposable
{
    /// <summary>Unsupported-type keys with this prefix are reported in Info but can't occlude, so they never quarantine a view.</summary>
    internal const string NonOccludingPrefix = "Not drawn (non-occluding) ";
    internal bool HasPotentialOccluderUnsupported => Unsupported.Keys.Any(k => !k.StartsWith(NonOccludingPrefix, StringComparison.Ordinal));
    private static long _totalPreparations;
    public static long TotalPreparations => Interlocked.Read(ref _totalPreparations);
    private readonly List<SceneLeaf> _leaves;
    internal IReadOnlyList<SceneLeaf> TransportLeaves => _leaves;
    private List<PreparedLeaf>? _prepared;
    /// <summary>Section validation verdicts, reused by every view of this scene and cleared with it.</summary>
    internal Sections.SectionVerdictCache SectionVerdicts { get; }
    internal IReadOnlyDictionary<string, int> Unsupported { get; }
    internal IReadOnlyList<string> Conversions { get; }
    public string Revision { get; }
    internal uint DocumentSerial { get; }
    public BoundingBox Bounds { get; }
    /// <summary>World input bounds captured once with the scene, shared by all view previews without native reads.</summary>
    internal IReadOnlyList<(BoundingBox Bounds, SourceSection Section)> FrameBounds { get; }
    /// <summary>The non-tight world box section classification reads from the prepared leaf, without preparing the scene.</summary>
    internal BoundingBox LooseBounds(int leaf)
    {
        var source = _leaves[leaf]; var placement = Combined(source.Chain);
        return source.Geometry.Value.LooseBounds(placement, () =>
        {
            try { using var placed = Place(source, placement); return placed.GetBoundingBox(false); }
            catch (InvalidOperationException) { return BoundingBox.Unset; } // The solve reports it.
        });
    }
    public double Tolerance { get; }
    internal bool Millimetres { get; }
    internal double MillimetresPerUnit { get; }
    internal double AngleTolerance { get; }
    public long EstimatedBytes { get; }
    public SceneCost Cost { get; }
    public int SourceCount => _leaves.Count;
    public int PreparationCount { get; private set; }
    public string VisibilityRevision { get; }
    internal IReadOnlyDictionary<string, SourceSection> SourceMetadata { get; }
    internal Experimental.IntervalVisibility.KeptDrawings? KeptDrawings => SectionVerdicts.KeptDrawings;
    internal PreparedScene(string revision, List<SceneLeaf> leaves, Dictionary<string, int> unsupported, double tolerance, bool millimetres = true, double angleTolerance = Math.PI / 180, double millimetresPerUnit = 1,
        Sections.CompletedSectionVerdicts? completedVerdicts = null, uint documentSerial = 0)
    {
        Millimetres = millimetres; AngleTolerance = angleTolerance; MillimetresPerUnit = millimetresPerUnit;
        DocumentSerial = documentSerial;
        using (var policy = new SceneHash())
        {
            policy.Add("completed-canonical-section-v1"); policy.Add("normalise-v2");
            policy.Add(Sections.SectionValidation.Policy); policy.Add(Sections.StableSectionCertificate.Route);
            policy.Add(millimetresPerUnit); policy.Add(millimetres); policy.Add(angleTolerance);
            if (completedVerdicts is not null) policy.Add(Encoding.UTF8.GetString(WorkerCodec.Encode(WorkerCodec.Fingerprint())));
            SectionVerdicts = new(completedVerdicts, policy.Finish(), documentSerial);
        }
        SourceMetadata = new ReadOnlyDictionary<string, SourceSection>(leaves.ToDictionary(l => l.Identity, l => l.Section, StringComparer.Ordinal));
        // Streamed, not one giant JSON string: the same fields, hashed in order.
        using (var hash = new SceneHash())
        {
            hash.Add("visibility-v2");
            foreach (var l in leaves)
            {
                hash.Add(l.Identity); hash.Add(l.Key); hash.Add(l.Path); hash.Add(l.SourceItem); hash.Add(l.Chain);
                hash.Add(l.Section.Transparent); hash.Add(l.Section.ObjectIds); hash.Add(l.Section.LayerIds);
            }
            foreach (var pair in unsupported.OrderBy(p => p.Key, StringComparer.Ordinal)) { hash.Add(pair.Key); hash.Add(pair.Value); }
            hash.Add(tolerance); hash.Add(millimetres); hash.Add(angleTolerance);
            VisibilityRevision = hash.Finish();
        }
        Revision = revision; _leaves = leaves; Unsupported = new ReadOnlyDictionary<string, int>(unsupported); Tolerance = tolerance;
        Conversions = Array.AsReadOnly(leaves.Where(l => l.Geometry.Value.Conversion is not null)
            .Select(l => $"Captured source {l.Identity}: {l.Geometry.Value.Conversion}")
            .Concat(leaves.Where(l => l.Chain.Length > 0 && Combined(l.Chain).SimilarityType == TransformSimilarityType.NotSimilarity)
                .Select(l => $"Captured source {l.Identity}: nonuniform transform; deformable geometry (curves to NURBS where required)")).ToArray());
        var bounds = BoundingBox.Empty;
        var frameBounds = new List<(BoundingBox Bounds, SourceSection Section)>(leaves.Count);
        long bytes = 0, faces = 0, triangles = 0, curvedFaces = 0, curvedEdges = 0;
        foreach (var leaf in leaves)
        {
            var transform = Combined(leaf.Chain);
            var leafBounds = leaf.Geometry.Value.Bounds(transform);
            bounds.Union(leafBounds);
            frameBounds.Add((leafBounds, leaf.Section));
            bytes += leaf.Geometry.Value.Bytes;
            faces += leaf.Geometry.Value.BrepFaces; triangles += leaf.Geometry.Value.MeshTriangles;
            curvedFaces += leaf.Geometry.Value.CurvedBrepFaces; curvedEdges += leaf.Geometry.Value.CurvedBrepEdges;
        }
        Bounds = bounds;
        FrameBounds = frameBounds.AsReadOnly();
        Cost = new(bytes, faces, triangles, leaves.Count) { CurvedBrepFaces = curvedFaces, CurvedBrepEdges = curvedEdges };
        EstimatedBytes = Cost.Estimate(1);
    }
    internal static Transform Combined(IEnumerable<Transform> chain)
    {
        var result = Transform.Identity;
        foreach (var transform in chain) result *= transform;
        return result;
    }
    /// <summary>An owned world copy of a leaf.</summary>
    internal static GeometryBase Place(SceneLeaf leaf, Transform transform)
    {
        var geometry = leaf.Geometry.Value.Copy();
        try
        {
            if (transform.SimilarityType == TransformSimilarityType.NotSimilarity && !geometry.IsDeformable)
            {
                if (geometry is Curve curve)
                { var deformable = curve.ToNurbsCurve(); geometry.Dispose(); geometry = deformable; }
                else if (!geometry.MakeDeformable()) throw new InvalidOperationException($"Nonuniform block transform unsupported for {geometry.GetType().Name} ({leaf.Identity}).");
            }
            if (!geometry.Transform(transform)) throw new InvalidOperationException($"Block transform failed ({leaf.Identity}); geometry was not drawn.");
            return geometry;
        }
        catch { geometry.Dispose(); throw; }
    }
    /// <param name="progress">Called with (prepared, total) every 128 leaves and at the end.</param>
    internal IReadOnlyList<PreparedLeaf> Prepare(CancellationToken token, Action<int, int>? progress = null)
    {
        if (_prepared is not null) return _prepared;
        var prepared = new List<PreparedLeaf>();
        try
        {
            foreach (var leaf in _leaves)
            {
                token.ThrowIfCancellationRequested();
                if ((prepared.Count & 127) == 0) progress?.Invoke(prepared.Count, _leaves.Count);
                var transform = Combined(leaf.Chain); var geometry = Place(leaf, transform);
                try
                {
                    // Transform reverses closed-solid orientation for odd reflections. Normalize after the whole chain.
                    if (geometry is Brep { SolidOrientation: BrepSolidOrientation.Inward } brep) brep.Flip();
                    if (geometry is Mesh { IsClosed: true } mesh && mesh.SolidOrientation() < 0) mesh.Flip(true, true, true);
                    prepared.Add(new(leaf.Identity, leaf.Path, geometry) { Section = leaf.Section, SourceItem = leaf.SourceItem, Canonical = Canonical(leaf, transform), Placement = transform, DefinitionKey = leaf.Key,
                        Enclosure = leaf.Enclosure });
                }
                catch { geometry.Dispose(); throw; }
            }
            _prepared = prepared; PreparationCount++; Interlocked.Increment(ref _totalPreparations);
            return prepared;
        }
        catch { foreach (var leaf in prepared) leaf.Geometry.Dispose(); throw; }
    }
    /// <summary>
    /// Rigid transforms (mirrors included) share the definition's key; a similarity adds its scale; anything else
    /// shares nothing. The scale is rounded to 12 significant digits, so the key and the canonical shape depend only
    /// on the definition and that number, never on a particular instance's rotation round-off.
    /// </summary>
    internal static Sections.SectionCanonical? Canonical(SceneLeaf leaf, Transform transform)
    {
        if (Scale(transform) is not { } scale) return null;
        var invariant = System.Globalization.CultureInfo.InvariantCulture; var definition = leaf.Geometry.Value;
        return scale == 1 ? new(leaf.Key, 1, definition.Copy) { Placement = transform }
            : new(leaf.Key + "|scale=" + scale.ToString("R", invariant), scale, definition.Copy) { Placement = transform };
    }
    /// <summary>By how much a placement makes its object larger, to 12 digits. Null when it changes its form.</summary>
    internal static double? Scale(Transform transform)
    {
        if (transform.SimilarityType == TransformSimilarityType.NotSimilarity) return null;
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var scale = double.Parse(Math.Cbrt(Math.Abs(transform.Determinant)).ToString("G12", invariant), invariant);
        return double.IsFinite(scale) && scale > 0 ? scale : null;
    }
    public void Dispose()
    {
        SectionVerdicts.Dispose();
        if (_prepared is not null) foreach (var leaf in _prepared) leaf.Geometry.Dispose();
        foreach (var leaf in _leaves) leaf.Geometry.Dispose();
    }
}

/// <summary>Bounded process cache; clear/eviction retires owners, never live jobs' leases.</summary>
public sealed class SceneCache : IDisposable
{
    public static SceneCache Shared { get; } = new();
    private readonly Dictionary<string, LeaseEntry<OwnedGeometry>> _geometry = new();
    private readonly Dictionary<string, LeaseEntry<PreparedScene>> _scenes = new();
    private readonly object _sync = new();
    // Apart, because a scene must not push out the geometry that the next one is made of.
    private readonly ByteLru<string> _keptGeometry, _keptScenes;
    internal Sections.CompletedSectionVerdicts CompletedVerdicts { get; } = new(observeDocumentClose: true);
    public SceneCache(long retainedBudget = 128L * 1024 * 1024)
    { _keptGeometry = new(retainedBudget); _keptScenes = new(retainedBudget); }
    public long RetainedBytes { get { lock (_sync) return _keptGeometry.RetainedBytes + _keptScenes.RetainedBytes; } }
    public int GeometryHits { get; private set; }
    public int SceneHits { get; private set; }
    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private readonly Dictionary<(uint Document, uint Object), string> _fingerprints = new();
    private const int MaximumFingerprints = 1_000_000;
    /// <summary>The content fingerprint of a document object's geometry, computed once per object instance. Rhino gives
    /// a replaced object (modified, moved, transformed) a new runtime serial number, so serial → content is stable; the
    /// fingerprint itself stays the cache identity (PLAN: content fingerprints plus stable identity).</summary>
    internal bool TryFingerprint(uint document, uint serial, out string fingerprint)
    { lock (_sync) return _fingerprints.TryGetValue((document, serial), out fingerprint!); }
    internal void RememberFingerprint(uint document, uint serial, string fingerprint)
    {
        lock (_sync)
        {
            if (_fingerprints.Count >= MaximumFingerprints) _fingerprints.Clear();
            _fingerprints.TryAdd((document, serial), fingerprint);
        }
    }
    /// <summary>A lease on cached normalised geometry, if present (no creation).</summary>
    internal LeaseEntry<OwnedGeometry>.Lease? TryGeometry(string key)
    {
        lock (_sync)
        {
            if (!_geometry.TryGetValue(key, out var found)) return null;
            GeometryHits++; _keptGeometry.Touch(key); return found.Acquire();
        }
    }
    internal LeaseEntry<OwnedGeometry>.Lease Geometry(string key, Func<OwnedGeometry> create)
    {
        lock (_sync)
        {
            if (_geometry.TryGetValue(key, out var found)) { GeometryHits++; _keptGeometry.Touch(key); return found.Acquire(); }
            var value = create();
            var bytes = value.Bytes;
            var entry = new LeaseEntry<OwnedGeometry>(value); var lease = entry.Acquire();
            _geometry.Add(key, entry);
            _keptGeometry.Add(key, bytes, () => { _geometry.Remove(key); entry.Dispose(); });
            return lease;
        }
    }
    internal LeaseEntry<PreparedScene>.Lease Scene(string key, List<SceneLeaf> leaves, Dictionary<string, int> unsupported, double tolerance, bool millimetres = true, double angleTolerance = Math.PI / 180, double millimetresPerUnit = 1, uint documentSerial = 0)
    {
        lock (_sync)
        {
            var cacheKey = millimetresPerUnit == 1 ? key : key + "/units=" + millimetresPerUnit.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            if (_scenes.TryGetValue(cacheKey, out var found))
            {
                SceneHits++; _keptScenes.Touch(cacheKey); foreach (var leaf in leaves) leaf.Geometry.Dispose(); return found.Acquire();
            }
            var scene = new PreparedScene(key, leaves, unsupported, tolerance, millimetres, angleTolerance, millimetresPerUnit, CompletedVerdicts, documentSerial);
            var added = new LeaseEntry<PreparedScene>(scene); var lease = added.Acquire();
            _scenes.Add(cacheKey, added);
            _keptScenes.Add(cacheKey, scene.EstimatedBytes, () => { _scenes.Remove(cacheKey); added.Dispose(); });
            return lease;
        }
    }
    public void Clear()
    {
        lock (_sync)
        {
            CompletedVerdicts.Clear();
            _keptScenes.Dispose(); _keptGeometry.Dispose();
            _fingerprints.Clear();
        }
    }
    public void Dispose() => Clear();
}
