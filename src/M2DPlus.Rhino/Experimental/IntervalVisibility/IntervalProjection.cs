using System.Runtime.CompilerServices;
using M2DPlus.Core;
using M2DPlus.Core.Experimental;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Rhino.Experimental.Shared;
using M2DPlus.Rhino.Services;
using Rhino.Geometry;
using Point = Rhino.Geometry.Point;

namespace M2DPlus.Rhino.Experimental.IntervalVisibility;

/// <summary>Projects one complete registration batch with <see cref="IntervalEngine"/>. Never calls HLD.</summary>
internal static class IntervalProjection
{
    internal sealed record Result(ViewDrawing Drawing, double MeshTolerance, bool Coarser, int Triangles, int Candidates, int Silhouettes,
        int InvalidInputs, long EstimatedBytes) : IDisposable
    {
        public void Dispose() => Drawing.Dispose();
    }

    /// <summary>A candidate as the engine sees it: vertices in view space, and the curve parameter at each.</summary>
    private sealed record Sampled(Candidate Candidate, NurbsCurve Curve, double[] Points, double[] Parameters);

    // Phase names, also read by the bench.
    internal const string Meshing = IntervalPolicy.Label + " meshing", Edges = IntervalPolicy.Label + " edges",
        Outlines = IntervalPolicy.Label + " silhouettes", Lines = IntervalPolicy.Label + " classification";

    internal static Result Solve(IReadOnlyList<VisibilityInput> inputs, ViewRequest view, Rectangle3d frame, double tolerance, double angle,
        double millimetresPerUnit, int threads, bool parallelNative, long budgetBytes, PhaseTimings phases, CancellationToken token, DrawingGeometry? store = null)
    {
        var finest = IntervalPolicy.MeshTolerance(tolerance, millimetresPerUnit);
        if (budgetBytes <= DrawingGeometry.Reservation || view.Cut is not null || store is { Retired: true }) store = null;
        var (result, coarser) = IntervalPolicy.WithinMemory(finest, millimetresPerUnit, mesh =>
        {
            var step = IntervalPolicy.IsCoarsest(mesh, millimetresPerUnit) ? 0 : IntervalPolicy.SampleStep;
            Result Attempt(DrawingGeometry? cache) =>
                Draw(inputs, view, frame, tolerance, angle, mesh, IntervalPolicy.FreeCurveError(finest, mesh),
                    step,
                    threads, parallelNative, budgetBytes - (cache is null ? 0 : DrawingGeometry.Reservation), phases, token, cache, store);
            long Census(VisibilityInput input)
            {
                token.ThrowIfCancellationRequested();
                using var phase = phases.Start(Meshing);
                var probe = new ProjectionBatch(IntervalPolicy.Label, RasterPolicy.MeshBytes, [input], view, frame,
                    tolerance, angle, 1, false, budgetBytes - DrawingGeometry.Reservation, token);
                try { return probe.Tessellate(mesh, store: store, censusOnly: true); }
                finally { probe.DisposeMeshes(); }
            }
            Result Retry(DrawingGeometry retained)
            {
                bool refused;
                try { refused = retained.CanProveRefusal(inputs, tolerance, mesh, budgetBytes, step, Census); }
                catch (MemoryRefusal)
                {
                    // A probe can hit the reduced limit without proving full-budget refusal.
                    refused = retained.Exceeds(inputs, tolerance, mesh, budgetBytes, step);
                }
                if (refused) throw new MemoryRefusal(IntervalPolicy.Label + " memory admission: census exceeds projection budget");
                retained.Clear();
                return Attempt(null);
            }
            token.ThrowIfCancellationRequested();
            if (store?.Exceeds(inputs, tolerance, mesh, budgetBytes, step) == true)
                throw new MemoryRefusal(IntervalPolicy.Label + " memory admission: tessellation exceeds projection budget");
            if (store?.Exceeds(inputs, tolerance, mesh, budgetBytes - DrawingGeometry.Reservation, step) == true)
                return Retry(store);
            store?.Trim(inputs, tolerance, mesh);
            try { return Attempt(store); }
            catch (Exception error) when (store != null && MemoryRefusal.Is(error))
            {
                // Cache pressure must never choose a coarser mesh or trigger HLD.
                if (store.Exceeds(inputs, tolerance, mesh, budgetBytes, step)) throw;
                return Retry(store);
            }
        });
        return result with { Coarser = coarser };
    }
    private static Result Draw(IReadOnlyList<VisibilityInput> inputs, ViewRequest view, Rectangle3d frame, double tolerance, double angle,
        double meshTolerance, double freeCurveError, int sampleStep, int threads, bool parallelNative, long budgetBytes, PhaseTimings phases, CancellationToken token, DrawingGeometry? store, DrawingGeometry? counts)
    {
        token.ThrowIfCancellationRequested();
        using var phase = phases.Start(Meshing);
        var batch = new ProjectionBatch(IntervalPolicy.Label, RasterPolicy.MeshBytes, inputs, view, frame, tolerance, angle, threads, parallelNative, budgetBytes, token, store, meshTolerance);
        var drawing = new ViewDrawing { Name = view.Name, Frame = frame, Settings = view.Settings, Tolerance = tolerance };
        var sampled = Array.Empty<Sampled?>(); var output = Array.Empty<List<DrawingPiece>?>();
        try
        {
            // A full-budget retry has no body cache, but its census can still prove that
            // this mesh cannot fit on the next solve. Never memoize transient failures.
            batch.Tessellate(meshTolerance, sampleStep, counts);
            batch.RetainedBytes = RasterPolicy.MeshBytes(batch.Triangles.Length);
            phase.Next(Edges); batch.AddEdges(); batch.DisposeMeshes(); // The triangles are copied; only mesh edges needed the meshes.
            batch.RetainedBytes = batch.Triangles.LongLength * Unsafe.SizeOf<RasterBuffer.Triangle>(); // The engine's own table takes less than the meshes did.
            phase.Next(Outlines); var silhouettes = batch.AddSilhouettes(faces: true);
            phase.Next(Lines);

            // As in Raster, these calls on owned curve copies run in parallel in every host.
            var candidates = batch.Candidates; var lineTolerance = IntervalPolicy.LineTolerance(meshTolerance);
            sampled = new Sampled?[candidates.Count]; long sampleBytes = 0;
            Parallel.For(0, candidates.Count, batch.Options, i =>
            {
                if (Sample(candidates[i], batch.WorldToLocal, lineTolerance, tolerance) is not { } line) return;
                sampled[i] = line;
                var used = Interlocked.Add(ref sampleBytes, line.Points.LongLength * 8 + line.Parameters.LongLength * 8 + (long)line.Curve.MemoryEstimate() + 128);
                if (batch.RetainedBytes + batch.CandidateBytes + used > budgetBytes)
                    throw new MemoryRefusal(IntervalPolicy.Label + " memory admission: sampled lines exceed budget");
            });
            var drawn = sampled.OfType<Sampled>().ToArray();
            var lines = new List<IntervalLine>(drawn.Length);
            foreach (var line in drawn)
            {
                var faces = line.Candidate.Faces;
                // A mesh edge is a side of its own triangles. Every other line and its faces are approximated separately.
                // A curve without a face may have been drawn on any of them.
                var error = line.Candidate.Input.Geometry is Mesh ? 0 : faces.Length == 0 ? freeCurveError : meshTolerance + lineTolerance + line.Candidate.Error;
                lines.Add(new(line.Points, faces.Length > 0 ? faces[0] : -1, faces.Length > 1 ? faces[1] : -1, error));
            }
            var pointLine = new Dictionary<int, int>();
            for (var i = 0; i < inputs.Count; i++)
                if (inputs[i].Geometry is Point point)
                { var p = batch.Local(point.Location); pointLine[i] = lines.Count; lines.Add(new([p.X, p.Y, p.Z])); }

            var held = checked(batch.RetainedBytes + sampleBytes);
            var solved = IntervalEngine.Solve(batch.Triangles, lines, tolerance, threads,
                budgetBytes - held - batch.CandidateBytes, token, store?.Cells);
            batch.RetainedBytes = checked(held + solved.EstimatedBytes);

            var pieces = solved.Pieces; var first = new int[lines.Count + 1];
            foreach (var piece in pieces) first[piece.Line + 1]++;
            for (var i = 0; i < lines.Count; i++) first[i + 1] += first[i];
            output = new List<DrawingPiece>?[drawn.Length];
            Parallel.For(0, drawn.Length, batch.Options, i =>
            {
                token.ThrowIfCancellationRequested();
                var line = drawn[i]; var made = output[i] = []; var parameters = new ParameterMap(line);
                for (var k = first[i]; k < first[i + 1]; k++)
                    if (batch.Piece(line.Candidate, line.Curve, parameters.At(pieces[k].From), parameters.At(pieces[k].To), pieces[k].Visible) is { } piece) made.Add(piece);
            });
            foreach (var made in output) { drawing.Pieces.AddRange(made!); made!.Clear(); }
            batch.AddPoints(drawing, (i, _) => pieces[first[pointLine[i]]].Visible);
            return new(drawing, meshTolerance, false, batch.Triangles.Length, candidates.Count, silhouettes, batch.InvalidInputs,
                checked(batch.RetainedBytes + batch.CandidateBytes + batch.OutputBytes));
        }
        catch
        {
            drawing.Dispose();
            foreach (var made in output) if (made is not null) foreach (var piece in made) piece.Dispose();
            throw;
        }
        finally
        {
            foreach (var line in sampled) line?.Curve.Dispose();
            batch.DisposeCandidates(); batch.DisposeMeshes();
        }
    }

    /// <summary>The candidate as a polyline within <paramref name="error"/> of the curve, or null when it projects to nothing.</summary>
    private static Sampled? Sample(Candidate candidate, Transform worldToLocal, double error, double tolerance)
    {
        var curve = candidate.Curve.ToNurbsCurve() ?? throw new InvalidOperationException("Candidate NURBS conversion failed");
        try
        {
            var points = new List<Point3d>(); var parameters = new List<double>();
            Point3d At(double t) { var p = curve.PointAt(t); p.Transform(worldToLocal); return p; }
            void Add(double t, Point3d p) { parameters.Add(t); points.Add(p); }
            var straight = curve.Degree == 1 && !curve.IsRational;
            var from = curve.Domain.Min; var start = At(from); Add(from, start);
            var knots = curve.Knots; // SpanDomain goes through all spans at every call, so a long polyline would take minutes
            for (var k = curve.Degree; k <= knots.Count - curve.Degree; k++)
            {
                var to = knots[k]; if (!(to > from)) continue;
                var end = At(to);
                if (!straight) Split(from, start, to, end, 16);
                Add(to, end); from = to; start = end;
            }
            // Compared by position at equal parameters, not by distance to the chord, so that a fraction of a segment is
            // also that fraction of its parameters: pieces are cut from the true curve there.
            void Split(double t0, Point3d p0, double t1, Point3d p1, int depth)
            {
                double Mix(double f) => t0 + (t1 - t0) * f;
                bool Near(double f, Point3d p) => p.DistanceTo(p0 + (p1 - p0) * f) <= error;
                var middle = At(Mix(.5));
                if (depth == 0 || Near(.5, middle) && Near(.25, At(Mix(.25))) && Near(.75, At(Mix(.75)))) return;
                Split(t0, p0, Mix(.5), middle, depth - 1); Add(Mix(.5), middle); Split(Mix(.5), middle, t1, p1, depth - 1);
            }
            double length = 0;
            for (var i = 1; i < points.Count; i++) length += Math.Sqrt(Square(points[i].X - points[i - 1].X) + Square(points[i].Y - points[i - 1].Y));
            if (length <= tolerance) { curve.Dispose(); return null; }
            var xyz = new double[points.Count * 3];
            for (var i = 0; i < points.Count; i++) (xyz[3 * i], xyz[3 * i + 1], xyz[3 * i + 2]) = (points[i].X, points[i].Y, points[i].Z);
            return new(candidate, curve, xyz, parameters.ToArray());
        }
        catch { curve.Dispose(); throw; }
    }
    private static double Square(double value) => value * value;

    /// <summary>Turns a fraction of a polyline's length into a curve parameter.</summary>
    private sealed class ParameterMap
    {
        private readonly double[] _parameters, _length;
        internal ParameterMap(Sampled line)
        {
            _parameters = line.Parameters; _length = new double[_parameters.Length]; var p = line.Points;
            for (var i = 1; i < _length.Length; i++)
                _length[i] = _length[i - 1] + Math.Sqrt(Square(p[3 * i] - p[3 * i - 3]) + Square(p[3 * i + 1] - p[3 * i - 2]) + Square(p[3 * i + 2] - p[3 * i - 1]));
        }
        internal double At(double fraction)
        {
            if (fraction <= 0) return _parameters[0];
            if (fraction >= 1) return _parameters[^1];
            var length = fraction * _length[^1]; var i = Array.BinarySearch(_length, length);
            if (i >= 0) return _parameters[i];
            i = Math.Clamp(~i, 1, _length.Length - 1);
            return _parameters[i - 1] + (_parameters[i] - _parameters[i - 1]) * (length - _length[i - 1]) / (_length[i] - _length[i - 1]);
        }
    }
}
