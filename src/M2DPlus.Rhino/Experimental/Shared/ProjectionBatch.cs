using M2DPlus.Rhino.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Core;
using M2DPlus.Rhino.Services;
using Rhino.DocObjects;
using Rhino.Geometry;
using Point = Rhino.Geometry.Point;

namespace M2DPlus.Rhino.Experimental.Shared;

/// <summary>A curve to classify. Adjacent are the faces of the edge it came from.</summary>
internal sealed record Candidate(Curve Curve, VisibilityInput Input, int[] Adjacent, string Feature, bool Profile = false)
{
    /// <summary>The faces the curve lies on: Adjacent, or for a silhouette the round face it outlines (only when asked for).</summary>
    internal int[] Faces { get; init; } = Adjacent;
    /// <summary>How far the curve itself may lie from those faces.</summary>
    internal double Error { get; init; }
}

/// <summary>
/// What the Raster and M2D+ engines both take from one complete registration batch: triangles in view space, edges,
/// tangent silhouettes and points, and the drawing pieces cut from them. Never calls HLD. It holds no visibility rule.
/// </summary>
/// <remarks>Native topology, meshing and silhouettes are serial in the interactive host.
/// Only owned headless workers may run these calls concurrently.</remarks>
internal sealed class ProjectionBatch
{
    private readonly string _engine;
    private readonly Func<long, long> _meshBytes;
    private readonly IReadOnlyList<VisibilityInput> _inputs;
    private readonly ViewRequest _view;
    private readonly Rectangle3d _frame;
    private readonly double _tolerance, _angle;
    private readonly bool _parallelNative;
    private readonly long _budget;
    private readonly CancellationToken _token;
    private readonly List<(Mesh Mesh, int Face)>?[] _meshes;
    private readonly int[] _faceOffsets;
    private readonly DrawingGeometry.Body?[]? _cached;
    private readonly BoundingBox[]? _inputBounds;
    private readonly double _cachedTolerance;
    private readonly System.Collections.Concurrent.ConcurrentBag<Curve> _curves = [];
    private int _invalidInputs;
    private long _candidateBytes, _outputBytes;

    internal ParallelOptions Options { get; }
    internal Transform WorldToLocal { get; }
    /// <summary>Of the prepared geometry, in view space.</summary>
    internal BoundingBox Bounds { get; }
    internal RasterBuffer.Triangle[] Triangles { get; private set; } = [];
    internal List<Candidate> Candidates { get; } = [];
    internal int InvalidInputs => _invalidInputs;
    internal long CandidateBytes => _candidateBytes;
    internal long OutputBytes => _outputBytes;
    /// <summary>What the engine holds besides candidates and output. Charged against the same budget.</summary>
    internal long RetainedBytes { get; set; }

    /// <param name="engine">Names the engine in refusals.</param>
    /// <param name="meshBytes">The engine's memory estimate for a number of triangles.</param>
    internal ProjectionBatch(string engine, Func<long, long> meshBytes, IReadOnlyList<VisibilityInput> inputs, ViewRequest view, Rectangle3d frame,
        double tolerance, double angle, int threads, bool parallelNative, long budgetBytes, CancellationToken token, DrawingGeometry? store = null, double meshTolerance = 0)
    {
        _engine = engine; _meshBytes = meshBytes; _inputs = inputs; _view = view; _frame = frame; _tolerance = tolerance; _angle = angle;
        _parallelNative = parallelNative; _budget = budgetBytes; _token = token;
        _meshes = new List<(Mesh, int)>?[inputs.Count];
        Options = new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = token };
        WorldToLocal = Transform.PlaneToPlane(frame.Plane, Plane.WorldXY);
        var bounds = BoundingBox.Empty;
        if (store is not null)
        {
            _cached = new DrawingGeometry.Body?[inputs.Count];
            _inputBounds = new BoundingBox[inputs.Count];
            _cachedTolerance = meshTolerance;
        }
        for (var i = 0; i < inputs.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var input = inputs[i];
            var hit = store is not null && DrawingGeometry.Identify(input, tolerance, meshTolerance) is { } key ? store.Find(key) : null;
            var box = hit is not null && hit.View == WorldToLocal ? hit.Bounds : input.Geometry.GetBoundingBox(WorldToLocal);
            if (_cached is not null) { _cached[i] = hit; _inputBounds![i] = box; }
            if (!box.IsValid) throw new ProjectionSourceRefusal("prepared geometry has no finite bounds");
            bounds.Union(box);
        }
        if (!bounds.IsValid) throw new ProjectionSourceRefusal("no finite prepared bounds");
        Bounds = bounds;
        _faceOffsets = new int[inputs.Count]; var nextFace = 0;
        for (var i = 0; i < inputs.Count; i++)
        { _faceOffsets[i] = nextFace; nextFace += inputs[i].Geometry is Brep brep ? brep.Faces.Count : inputs[i].Geometry is Mesh m ? m.Faces.Count : 1; }
    }

    private void NativeFor(Action<int> body)
    {
        if (_parallelNative) Parallel.For(0, _inputs.Count, Options, body);
        else for (var i = 0; i < _inputs.Count; i++) { _token.ThrowIfCancellationRequested(); body(i); }
    }

    internal RasterBuffer.Vertex Local(Point3d p)
    { p.Transform(WorldToLocal); return new(p.X, p.Y, p.Z); }

    /// <summary>Meshes every input and fills <see cref="Triangles"/>. May be repeated with another tolerance.</summary>
    /// <param name="longFacets">Facets may be as long and thin as their face. Only for an engine that keeps a face from hiding its own outline.</param>
    internal long Tessellate(double meshTolerance, int sampleStep = 0, DrawingGeometry? store = null, bool censusOnly = false, bool longFacets = true)
    {
        DisposeMeshes(); _invalidInputs = 0;
        var meshFaces = new int[_inputs.Count][][];
        var triangleCounts = new int[_inputs.Count];
        var cached = meshTolerance == _cachedTolerance ? _cached : null;
        var valid = new bool[_inputs.Count];
        long meshTriangles = 0;
        // Census the sample in its final slots. On admission keep both the meshes and
        // their index arrays. Extraction below still runs exactly once in source order.
        var sampleCount = sampleStep > 0 ? _inputs.Count / sampleStep : 0;
        if (sampleCount > 0)
        {
            if (_parallelNative) Parallel.For(0, sampleCount, Options, j => Census((j + 1) * sampleStep - 1));
            else for (var j = 0; j < sampleCount; j++) Census((j + 1) * sampleStep - 1);
            if (_meshBytes(checked(meshTriangles * _inputs.Count) / sampleCount) > _budget)
                throw new MemoryRefusal(_engine + " memory admission: tessellation is expected to exceed projection budget");
        }
        NativeFor(i => { if (_meshes[i] is null) Census(i); });

        void Census(int i)
        {
            _token.ThrowIfCancellationRequested();
            valid[i] = cached?[i]?.Valid ?? _inputs[i].Geometry.IsValid;
            if (!valid[i]) Interlocked.Increment(ref _invalidInputs);
            var batch = _meshes[i] = [];
            if (cached?[i] is { } hit)
            {

                triangleCounts[i] = hit.Count;
                if (_meshBytes(Interlocked.Add(ref meshTriangles, hit.Count)) > _budget)
                    throw new MemoryRefusal(_engine + " memory admission: tessellation exceeds projection budget");
                return;
            }
            using var parameters = new MeshingParameters
            {
                Tolerance = meshTolerance,
                RelativeTolerance = 0,
                RefineGrid = true,
                DoublePrecision = true,
                JaggedSeams = false,
                SimplePlanes = true,
                MinimumEdgeLength = Math.Min(_tolerance, meshTolerance),
                GridAngle = .2,
                RefineAngle = .2
            };
            // The default of 6 slices a long thin face into rings, about 15 times the triangles. Large values are
            // no substitute for 0: with 1000 a facet came out 204 mm off its face.
            if (longFacets) parameters.GridAspectRatio = 0;
            switch (_inputs[i].Geometry)
            {
                case Brep b:
                    // The usual result is one render mesh per face. Degenerate faces can be
                    // omitted by the whole-Brep mesher, so use explicit face ownership on mismatch.
                    var parts = Mesh.CreateFromBrep(b, parameters) ?? throw new InvalidOperationException("Brep tessellation failed");
                    if (parts.Length != b.Faces.Count)
                    {
                        foreach (var part in parts) part.Dispose();
                        for (var f = 0; f < b.Faces.Count; f++)
                        {
                            _token.ThrowIfCancellationRequested();
                            using var single = b.Faces[f].DuplicateFace(false);
                            var faceMeshes = Mesh.CreateFromBrep(single, parameters) ?? [];
                            if (faceMeshes.Length == 0)
                            {
                                // A view-scale tolerance can exceed a small face's dimensions.
                                // Retry at document tolerance instead of silently dropping thin material.
                                using var retry = new MeshingParameters(parameters)
                                {
                                    Tolerance = _tolerance,
                                    MinimumEdgeLength = 0,
                                    SimplePlanes = false,
                                    GridMinCount = 16
                                };
                                faceMeshes = Mesh.CreateFromBrep(single, retry) ?? [];
                            }
                            if (faceMeshes.Length == 0)
                            {
                                using var area = AreaMassProperties.Compute(single);
                                if (area is null || area.Area > _tolerance * _tolerance)
                                    throw new NotSupportedException("a prepared face could not be tessellated");
                            }
                            foreach (var part in faceMeshes) batch.Add((part, _faceOffsets[i] + f));
                        }
                    }
                    else for (var f = 0; f < parts.Length; f++) batch.Add((parts[f], _faceOffsets[i] + f));
                    break;
                case Mesh m: batch.Add((m.DuplicateMesh(), _faceOffsets[i])); break;
                case Curve or Point: break;
                default: throw new ProjectionSourceRefusal("Prepared registration type: " + _inputs[i].Geometry.GetType().Name);
            }
            // TriangleCount/QuadCount omit invalid faces, but the legacy extractor
            // emitted every stored face. Retain all four indices, including repeated
            // ones, and use the same C != D split for the census and extraction.
            // These retained indices are covered by the per-triangle mesh envelope.
            var minimumCount = batch.Sum(p => (long)p.Mesh.Faces.Count);
            var identity = store is null ? null : DrawingGeometry.Identify(_inputs[i], _tolerance, meshTolerance);
            if (identity is { } partialKey) store!.RecordCount(partialKey, minimumCount, complete: false);
            if (_meshBytes(Interlocked.Add(ref meshTriangles, minimumCount)) > _budget)
                throw new MemoryRefusal(_engine + " memory admission: tessellation exceeds projection budget");
            var faces = meshFaces[i] = new int[batch.Count][];
            long count = 0;
            for (var m = 0; m < batch.Count; m++)
            {
                var indices = faces[m] = batch[m].Mesh.Faces.ToIntArray(false);
                for (var f = 0; f < indices.Length; f += 4)
                {
                    if ((f & 16383) == 0) _token.ThrowIfCancellationRequested();
                    count += indices[f + 2] == indices[f + 3] ? 1 : 2;
                }
            }
            triangleCounts[i] = checked((int)count);
            if (identity is { } fullKey) store!.RecordCount(fullKey, count);
            if (_meshBytes(Interlocked.Add(ref meshTriangles, count - minimumCount)) > _budget)
                throw new MemoryRefusal(_engine + " memory admission: tessellation exceeds projection budget");
        }
        if (censusOnly) return meshTriangles;
        var triangles = new RasterBuffer.Triangle[checked((int)meshTriangles)];
        var triangleOffsets = new int[_inputs.Count + 1];
        for (var i = 0; i < _inputs.Count; i++) triangleOffsets[i + 1] = checked(triangleOffsets[i] + triangleCounts[i]);
        long extractionBytes = 0;
        long available = store?.Available ?? 0;
        NativeFor(i =>
        {
            var triangleIndex = triangleOffsets[i];
            var hit = cached?[i];
            var key = cached is null || hit is not null || _inputs[i].Geometry is not Brep ? null : DrawingGeometry.Identify(_inputs[i], _tolerance, meshTolerance);
            DrawingGeometry.Face[]? faces = null;
            long size = 0;
            if (key is { } k)
            {
                size = 768L + (k.Definition.Length + k.Source.Length) * 2L;
                for (var m = 0; m < _meshes[i]!.Count; m++)
                    size += 160L + _meshes[i]![m].Mesh.Vertices.Count * 24L + meshFaces[i][m].LongLength * 4;
                // Reserve before cloning. Concurrent extractors share the same remaining allowance.
                if (Interlocked.Add(ref available, -size) >= 0) faces = new DrawingGeometry.Face[_meshes[i]!.Count];
                else Interlocked.Add(ref available, size);
            }
            for (var m = 0; m < (hit?.Faces.Length ?? _meshes[i]!.Count); m++)
            {
                var saved = hit?.Faces[m];
                var mesh = saved is null ? _meshes[i]![m].Mesh : null;
                var face = saved is null ? _meshes[i]![m].Face : _faceOffsets[i] + saved.LocalFace;
                var indices = saved?.Indices ?? meshFaces[i][m];
                var scratch = checked(32L + (saved?.Points.Length ?? mesh!.Vertices.Count) * 24L);
                var active = Interlocked.Add(ref extractionBytes, scratch);
                try
                {
                    if (_meshBytes(meshTriangles) + active > _budget)
                        throw new MemoryRefusal(_engine + " memory admission: bulk vertex extraction exceeds budget");
                    var vertices = saved is null ? mesh!.Vertices.ToPoint3dArray() : (Point3d[])saved.Points.Clone();
                    if (faces is not null) faces[m] = new((Point3d[])vertices.Clone(), indices, face - _faceOffsets[i]);
                    for (var v = 0; v < vertices.Length; v++)
                    {
                        if ((v & 4095) == 0) _token.ThrowIfCancellationRequested();
                        vertices[v].Transform(WorldToLocal);
                    }
                    RasterBuffer.Vertex Vertex(int index)
                    { var p = vertices[index]; return new(p.X, p.Y, p.Z); }
                    for (var f = 0; f < indices.Length; f += 4)
                    {
                        if ((f & 16383) == 0) _token.ThrowIfCancellationRequested();
                        var id = _inputs[i].Geometry is Mesh ? face + f / 4 : face;
                        var a = Vertex(indices[f]); var b = Vertex(indices[f + 1]); var c = Vertex(indices[f + 2]);
                        triangles[triangleIndex++] = new(a, b, c, id);
                        if (indices[f + 2] != indices[f + 3]) triangles[triangleIndex++] = new(a, c, Vertex(indices[f + 3]), id);
                    }
                }
                finally
                {
                    Interlocked.Add(ref extractionBytes, -scratch);
                }
            }
            if (triangleIndex != triangleOffsets[i + 1]) throw new InvalidOperationException("Tessellation triangle census changed during extraction");
            if (faces is not null && key is { } identity) store!.Remember(identity, new(faces, triangleCounts[i], size, valid[i], WorldToLocal, _inputBounds![i]));
        });
        Triangles = triangles;
        return meshTriangles;
    }

    private Candidate Own(Curve curve, VisibilityInput input, int[] adjacent, string feature, bool profile = false)
    {
        _curves.Add(curve);
        var used = Interlocked.Add(ref _candidateBytes, checked((long)curve.MemoryEstimate() + 256 + adjacent.Length * 4));
        if (RetainedBytes + used > _budget) throw new MemoryRefusal(_engine + " memory admission: candidate curves exceed budget");
        return new(curve, input, adjacent, feature, profile);
    }

    /// <summary>Adds edges and wires in source order. Needs the meshes of mesh inputs.</summary>
    internal void AddEdges(bool diagnosticFeatures = false)
    {
        var batches = new List<Candidate>[_inputs.Count];
        NativeFor(i =>
        {
            var input = _inputs[i]; var batch = batches[i] = [];
            if (input.Geometry is Brep b)
            {
                foreach (var edge in b.Edges)
                {
                    _token.ThrowIfCancellationRequested();
                    var adjacent = edge.AdjacentFaces(); var seam = adjacent is [var a, var z] && a == z;
                    if (seam ? _view.Settings?.Seams != true : edge.IsSmoothManifoldEdge(_angle) && _view.Settings?.Tangents != true) continue;
                    batch.Add(Own(edge.DuplicateCurve(), input, adjacent.Select(f => _faceOffsets[i] + f).ToArray(),
                        seam ? "seam" : !diagnosticFeatures ? "edge" : adjacent.Any(f => b.Faces[f].IsPlanar(_tolerance)) ? "cap / sharp edge" : "curved trim / contact edge")
                        with { Error = double.IsFinite(edge.Tolerance) ? Math.Clamp(edge.Tolerance, 0, 10 * _tolerance) : 0 });
                }
            }
            else if (input.Geometry is Curve c) batch.Add(Own(c.DuplicateCurve(), input, [], "wire / glass / contact feature"));
            else if (input.Geometry is Mesh)
            {
                var m = _meshes[i]![0].Mesh; // Owned tessellation copy; never mutate a shared prepared mesh.
                m.FaceNormals.ComputeFaceNormals();
                for (var e = 0; e < m.TopologyEdges.Count; e++)
                {
                    _token.ThrowIfCancellationRequested();
                    var faces = m.TopologyEdges.GetConnectedFaces(e);
                    var normals = faces.Select(f => (Vector3d)m.FaceNormals[f]).ToArray();
                    var profile = normals.Length == 2 && (normals[0] * _view.Direction) * (normals[1] * _view.Direction) <= 0;
                    var sharp = normals.Length != 2 || Vector3d.VectorAngle(normals[0], normals[1]) > _angle;
                    if (profile || sharp || _view.Settings?.Tangents == true)
                        batch.Add(Own(new LineCurve(m.TopologyEdges.EdgeLine(e)), input, faces.Select(f => _faceOffsets[i] + f).ToArray(), "mesh edge", profile));
                }
            }
        });
        foreach (var batch in batches) Candidates.AddRange(batch);
    }

    /// <summary>Adds native tangency curves, which preserve exact loci, and returns their number.</summary>
    /// <param name="faces">Also find the round face each one outlines.</param>
    internal int AddSilhouettes(bool faces = false)
    {
        var batches = new List<Candidate>[_inputs.Count];
        NativeFor(i =>
        {
            var batch = batches[i] = [];
            if (_inputs[i].Geometry is not Brep b) return;
            var native = Silhouette.Compute(b, SilhouetteType.Tangent, _view.Direction, _tolerance, _angle) ?? [];
            try
            {
                foreach (var s in native)
                {
                    _token.ThrowIfCancellationRequested();
                    if (s.Curve is not { } c) continue;
                    var candidate = Own(c.DuplicateCurve(), _inputs[i], [], "native tangent silhouette", true);
                    batch.Add(!faces ? candidate : candidate with
                    { Faces = OutlinedFaces(b, s).Select(f => _faceOffsets[i] + f).ToArray(), Error = _tolerance });
                }
            }
            finally { foreach (var s in native) s.Curve?.Dispose(); }
        });
        foreach (var batch in batches) Candidates.AddRange(batch);
        return batches.Sum(b => b.Count);
    }
    private static int[] OutlinedFaces(Brep brep, Silhouette silhouette)
    {
        var at = silhouette.GeometryComponentIndex;
        if (at.ComponentIndexType is not (ComponentIndexType.BrepFace or ComponentIndexType.BrepEdge) &&
            !brep.ClosestPoint(silhouette.Curve.PointAt(silhouette.Curve.Domain.Mid), out _, out at, out _, out _, 0, out _)) return [];
        return at.ComponentIndexType switch
        {
            ComponentIndexType.BrepFace when at.Index >= 0 && at.Index < brep.Faces.Count => [at.Index],
            ComponentIndexType.BrepEdge when at.Index >= 0 && at.Index < brep.Edges.Count => brep.Edges[at.Index].AdjacentFaces(),
            _ => []
        };
    }

    /// <summary>One stretch of a candidate as a drawing piece, or null when it is not to be drawn.</summary>
    /// <param name="curve">The candidate's curve in NURBS form.</param>
    internal DrawingPiece? Piece(Candidate candidate, NurbsCurve curve, double start, double end, bool visible)
    {
        if (end <= start || !visible && _view.Settings?.Hidden == false) return null;
        var depth = curve.Trim(start, end); if (depth is null) return null;
        var part = depth.DuplicateCurve();
        if (!part.Transform(Transform.PlanarProjection(_frame.Plane)))
        {
            var box = depth.GetBoundingBox(WorldToLocal); depth.Dispose(); part.Dispose();
            if (Math.Sqrt(box.Diagonal.X * box.Diagonal.X + box.Diagonal.Y * box.Diagonal.Y) <= _tolerance) return null;
            throw new InvalidOperationException("Output NURBS projection failed");
        }
        if (part.GetLength() <= _tolerance) { depth.Dispose(); part.Dispose(); return null; }
        try
        {
            var used = Interlocked.Add(ref _outputBytes, checked((long)part.MemoryEstimate() + (long)depth.MemoryEstimate() + 1024));
            if (RetainedBytes + _candidateBytes + used > _budget)
                throw new MemoryRefusal(_engine + " memory admission: output fragments exceed budget");
            return new(part, candidate.Input.Source, visible ? LineClass.Visible : LineClass.Hidden, depth)
            { Profile = candidate.Profile, FarCandidate = candidate.Input.Far };
        }
        catch { part.Dispose(); depth.Dispose(); throw; }
    }

    /// <summary>Draws the visible points and counts the hidden ones.</summary>
    /// <param name="visible">Of the input with this index.</param>
    internal void AddPoints(ViewDrawing drawing, Func<int, Point, bool> visible)
    {
        for (var i = 0; i < _inputs.Count; i++)
        {
            _token.ThrowIfCancellationRequested();
            if (_inputs[i].Geometry is not Point point) continue;
            if (!visible(i, point)) { drawing.HiddenPoints++; continue; }
            var p = point.Location; p.Transform(Transform.PlanarProjection(_frame.Plane));
            drawing.Pieces.Add(new(new Point(p), _inputs[i].Source, LineClass.Visible, new Point(point.Location)));
        }
    }

    internal void DisposeMeshes()
    {
        for (var i = 0; i < _meshes.Length; i++)
        {
            if (_meshes[i] is { } batch) foreach (var (mesh, _) in batch) mesh.Dispose();
            _meshes[i] = null;
        }
    }
    internal void DisposeCandidates() { foreach (var curve in _curves) curve.Dispose(); }
}

/// <summary>A deterministic source/domain refusal, distinct from live memory admission or native failure.</summary>
internal sealed class ProjectionSourceRefusal(string message) : NotSupportedException(message);

