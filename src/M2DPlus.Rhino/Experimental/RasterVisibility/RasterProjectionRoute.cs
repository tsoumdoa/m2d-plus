using M2DPlus.Core;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Rhino.Services;

namespace M2DPlus.Rhino.Experimental.RasterVisibility;

/// <summary>The Raster side of <see cref="Shared.ProjectionRoute"/>.</summary>
internal static class RasterProjectionRoute
{
    internal static void Project(IReadOnlyList<VisibilityInput> ordered, ViewDrawing output, ViewRequest view,
        NativeSettings settings, PreparedScene scene, long budget, CancellationToken token)
    {
        using var phase = output.Phases.Start("raster visibility");
        var span = scene.Bounds.Diagonal.Length;
        var resolution = Math.Clamp((int)Math.Min(RasterPolicy.MaximumResolution, span / (output.Tolerance * 64)), 64, RasterPolicy.MaximumResolution);
        using var result = RasterProjection.Solve(ordered, view, output.Frame, output.Tolerance,
            scene.AngleTolerance, resolution, settings.MultipleThreads ? Math.Min(16, Environment.ProcessorCount) : 1, token: token, budgetBytes: budget, parallelNative: settings.IsWorker);
        token.ThrowIfCancellationRequested();
        // Publish only a complete projection. Sections, crop, precedence and presentation stay with their callers.
        output.Pieces.AddRange(result.Drawing.Pieces); result.Drawing.Pieces.Clear();
        output.HiddenPoints += result.Drawing.HiddenPoints;
        output.MultipleThreads = result.Drawing.MultipleThreads;
        output.RasterPixel = result.Drawing.RasterPixel * scene.MillimetresPerUnit;
        output.RasterTriangles = result.Drawing.RasterTriangles; output.RasterCandidates = result.Drawing.RasterCandidates;
        output.RasterEstimatedBytes = result.Drawing.RasterEstimatedBytes;
        output._diagnostics.Add($"raster engine: approximate, pixel-limited visibility; small gaps, contacts, grazing faces and duplicate strokes may differ from HLD; visibility not certified. Policy={RasterPolicy.Identity}.");
        if (result.Timings.InvalidInputs > 0)
            output._diagnostics.Add($"raster engine: {result.Timings.InvalidInputs} prepared geometries fail Rhino validity checks; their tessellations and linework are approximate, not certified.");
        output._diagnostics.Add($"Raster threading: native={(settings.IsWorker && settings.MultipleThreads ? "parallel (isolated worker)" : "serial")}; managed={(output.MultipleThreads ? "parallel" : "serial")}; reserved projection bytes={budget}.");
        output._diagnostics.Add($"Raster: triangles={output.RasterTriangles}; candidates={output.RasterCandidates}; estimated projection bytes={output.RasterEstimatedBytes}; mesh tolerance={result.Timings.MeshTolerance:G6} document units.");
    }
}
