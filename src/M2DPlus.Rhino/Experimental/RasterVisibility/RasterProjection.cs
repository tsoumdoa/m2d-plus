using System.Diagnostics;
using M2DPlus.Core;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Rhino.Experimental.Shared;
using M2DPlus.Rhino.Services;
using Rhino.Geometry;

namespace M2DPlus.Rhino.Experimental.RasterVisibility;

/// <summary>Complete experimental projection of the same owned registration batch as HLD. Never calls HLD.</summary>
internal static class RasterProjection
{
    internal sealed record Metrics(int RequestedResolution, int Width, int Height, double Pixel, double MeshTolerance,
        long BufferBytes, int Triangles, int Candidates, int Silhouettes, int MeshSilhouetteSegments, int InvalidInputs,
        double Tessellate, double Raster, double Silhouette, double MeshSilhouette, double Edges, double Classify, double Total);
    internal sealed class Result(ViewDrawing drawing, Metrics metrics, List<Candidate> candidates) : IDisposable
    {
        internal ViewDrawing Drawing { get; } = drawing;
        internal Metrics Timings { get; } = metrics;
        internal List<Candidate> Candidates { get; } = candidates;
        public void Dispose() { Drawing.Dispose(); foreach (var candidate in Candidates) candidate.Curve.Dispose(); }
    }
    internal static Result Solve(IReadOnlyList<VisibilityInput> inputs, ViewRequest view, Rectangle3d frame,
        double tolerance, double angle, int resolution, int threads, bool meshSilhouettes = false, CancellationToken token = default, long budgetBytes = long.MaxValue, bool parallelNative = false, bool diagnosticFeatures = false)
    {
        if (meshSilhouettes) throw new NotSupportedException("Mesh silhouettes are a retired stage 0 measurement alternative");
        token.ThrowIfCancellationRequested();
        var total = Stopwatch.StartNew();
        var prepared = new ProjectionBatch("raster", RasterPolicy.MeshBytes, inputs, view, frame, tolerance, angle, threads, parallelNative, budgetBytes, token);
        var worldToLocal = prepared.WorldToLocal; var options = prepared.Options; var candidates = prepared.Candidates;
        var bounds = prepared.Bounds;
        var pad = Math.Max(tolerance * 16, bounds.Diagonal.Length * .01);
        bounds.Inflate(pad);
        var spanX = bounds.Max.X - bounds.Min.X; var spanY = bounds.Max.Y - bounds.Min.Y;
        var nominalPixel = Math.Max(spanX, spanY) / resolution;
        var meshTolerance = RasterPolicy.MeshTolerance(tolerance, nominalPixel);
        var output = new List<DrawingPiece>?[0];
        var drawing = new ViewDrawing { Name = view.Name, Frame = frame, Settings = view.Settings, Tolerance = tolerance, MultipleThreads = threads > 1 };
        var clock = Stopwatch.StartNew();
        try
        {
            prepared.Tessellate(meshTolerance, longFacets: false); var triangles = prepared.Triangles;
            var tessellate = clock.Elapsed.TotalSeconds; clock.Restart();
            var grid = new RasterBuffer(bounds.Min.X, bounds.Min.Y, spanX, spanY, resolution, triangles, threads,
                orderTriangles: false, allowPixelHints: true, budgetBytes: budgetBytes, token: token);
            prepared.RetainedBytes = grid.EstimatedBytes;
            var raster = clock.Elapsed.TotalSeconds; clock.Restart();
            prepared.AddEdges(diagnosticFeatures);
            var edges = clock.Elapsed.TotalSeconds; clock.Restart();
            // Native tangency curves preserve exact loci. Time this independently from meshing and classification.
            var silhouettes = prepared.AddSilhouettes();
            var silhouette = clock.Elapsed.TotalSeconds;
            const double meshSilhouette = 0; const int meshCount = 0;
            if (RasterPolicy.ShouldOrderBins(triangles.Length, candidates.Count))
            {
                var ordering = Stopwatch.StartNew();
                grid.Order(threads, token);
                raster += ordering.Elapsed.TotalSeconds;
            }
            clock.Restart();
            output = new List<DrawingPiece>?[candidates.Count];
            // Short cold solves otherwise spend their classification in tier-0/OSR.
            // Scope eager optimization to this loop, not the host runtime.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            void Classify(int i)
            {
                var candidate = candidates[i]; using var curve = candidate.Curve.ToNurbsCurve(); var batch = output[i] = [];
                using var flat = curve.DuplicateCurve();
                if (!flat.Transform(Transform.PlanarProjection(frame.Plane)))
                {
                    var box = curve.GetBoundingBox(worldToLocal);
                    if (Math.Sqrt(box.Diagonal.X * box.Diagonal.X + box.Diagonal.Y * box.Diagonal.Y) <= tolerance) return;
                    throw new InvalidOperationException("Candidate NURBS projection failed");
                }
                var length = flat.GetLength(); if (length <= tolerance) return;
                var count = Math.Max(1, checked((int)Math.Ceiling(length / (grid.Pixel * .4))));
                if (count > 250_000) throw new NotSupportedException("candidate sample count exceeds memory admission");
                var bias = RasterPolicy.DepthAllowance(tolerance, meshTolerance);
                var stations = flat.DivideByCount(count, true) ?? throw new InvalidOperationException("Candidate division failed");
                bool Visible(double t) => grid.Visible(prepared.Local(curve.PointAt(t)), bias, token);
                var start = curve.Domain.Min; var previousT = start; var previous = Visible(start);
                void Emit(double end) { if (prepared.Piece(candidate, curve, start, end, previous) is { } piece) batch.Add(piece); }
                foreach (var t in stations)
                {
                    token.ThrowIfCancellationRequested();
                    var visible = Visible(t);
                    if (visible != previous)
                    {
                        var lo = previousT; var hi = t;
                        for (var refine = 0; refine < 8; refine++)
                        { var mid = (lo + hi) * .5; if (Visible(mid) == previous) lo = mid; else hi = mid; }
                        var boundary = (lo + hi) * .5; Emit(boundary); start = boundary; previous = visible;
                    }
                    previousT = t;
                }
                Emit(curve.Domain.Max);
            }
            Parallel.For(0, candidates.Count, options, Classify);
            foreach (var batch in output) if (batch is not null) { drawing.Pieces.AddRange(batch); batch.Clear(); }
            prepared.AddPoints(drawing, (_, point) => grid.Visible(prepared.Local(point.Location), RasterPolicy.DepthAllowance(tolerance, meshTolerance), token));
            var classify = clock.Elapsed.TotalSeconds;
            drawing.RasterRan = true; drawing.RasterPixel = grid.Pixel;
            drawing.RasterTriangles = triangles.Length; drawing.RasterCandidates = candidates.Count;
            drawing.RasterEstimatedBytes = checked(grid.EstimatedBytes + prepared.CandidateBytes + prepared.OutputBytes);
            // The complete projection includes tessellation, raster, candidates and classification.
            var seconds = total.Elapsed.TotalSeconds;
            drawing.Seconds = seconds;
            return new(drawing, new(resolution, grid.Width, grid.Height, grid.Pixel, meshTolerance, grid.Bytes,
                triangles.Length, candidates.Count, silhouettes, meshCount, prepared.InvalidInputs, tessellate, raster, silhouette, meshSilhouette, edges, classify, seconds), candidates);
        }
        catch
        {
            drawing.Dispose(); prepared.DisposeCandidates();
            foreach (var batch in output) if (batch is not null) foreach (var piece in batch) piece.Dispose();
            throw;
        }
        finally { prepared.DisposeMeshes(); }
    }
}
