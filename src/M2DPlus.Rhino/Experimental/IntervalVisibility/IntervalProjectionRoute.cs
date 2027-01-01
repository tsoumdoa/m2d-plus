using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Rhino.Services;

namespace M2DPlus.Rhino.Experimental.IntervalVisibility;

/// <summary>The M2D+ side of <see cref="Shared.ProjectionRoute"/>.</summary>
internal static class IntervalProjectionRoute
{
    internal static void Project(IReadOnlyList<VisibilityInput> ordered, ViewDrawing output, ViewRequest view,
        NativeSettings settings, PreparedScene scene, long budget, CancellationToken token)
    {
        var threads = settings.MultipleThreads ? Math.Min(16, Environment.ProcessorCount) : 1;
        var store = view.Cut is null && budget >= RasterPolicy.ProjectionEstimate(scene.Cost) ? scene.GeometryStore : null;
        using var result = IntervalProjection.Solve(ordered, view, output.Frame, output.Tolerance, scene.AngleTolerance,
            scene.MillimetresPerUnit, threads, settings.IsWorker, budget, output.Phases, token, store);
        token.ThrowIfCancellationRequested();
        // Publish only a complete projection. Sections, crop, precedence and presentation stay with their callers.
        output.Pieces.AddRange(result.Drawing.Pieces); result.Drawing.Pieces.Clear();
        output.HiddenPoints += result.Drawing.HiddenPoints;
        output.MultipleThreads = threads > 1;
        const string Name = IntervalPolicy.Label;
        output._diagnostics.Add(FormattableString.Invariant($"{Name} engine: experimental; curved faces are approximated by flat facets within about {result.MeshTolerance * scene.MillimetresPerUnit:G3} mm; small gaps, contacts, grazing faces and duplicate strokes may differ from HLD; visibility not certified. Policy={IntervalPolicy.Identity}."));
        if (result.Coarser)
        {
            // The view's key holds the scene's cost, and with it the full reservation. It does not know that less was free.
            if (budget < RasterPolicy.ProjectionEstimate(scene.Cost)) output.Reuse = DrawingReuse.NonReusable;
            output._diagnostics.Add($"{Name} engine: a finer mesh did not fit the memory reserved for this view, so curved faces are coarser than usual.");
        }
        if (result.InvalidInputs > 0)
            output._diagnostics.Add($"{Name} engine: {result.InvalidInputs} prepared geometries fail Rhino validity checks; their tessellations and linework are approximate, not certified.");
        if (result.BodiesMeshedByRhino > 0)
            output._diagnostics.Add($"{Name} meshing: Rhino's mesher did {result.BodiesMeshedByRhino} of {result.Bodies} solids and surfaces.");
        output._diagnostics.Add($"{Name} threading: native={(settings.IsWorker && threads > 1 ? "parallel (isolated worker)" : "serial")}; managed={(threads > 1 ? "parallel" : "serial")}; reserved projection bytes={budget}.");
        output._diagnostics.Add(FormattableString.Invariant($"{Name}: triangles={result.Triangles}; candidates={result.Candidates}; silhouettes={result.Silhouettes}; estimated projection bytes={result.EstimatedBytes}; mesh tolerance={result.MeshTolerance:G6} document units."));
    }
}
