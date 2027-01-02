using M2DPlus.Core;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Rhino.Experimental.RasterVisibility;
using M2DPlus.Rhino.Services;

namespace M2DPlus.Rhino.Experimental.Shared;

/// <summary>Sends a complete prepared registration batch to Raster or to HLD. Raster draws the whole view or none of it: on refusal,
/// ordinary failure or too little memory the whole batch goes to HLD with a grey remark. M2D+ has drawn its views before, or is not asked again.</summary>
internal static class ProjectionRoute
{
    internal static void Solve(IReadOnlyList<VisibilityInput> inputs, ViewDrawing output, ViewRequest view,
        NativeSettings settings, PreparedScene scene, CancellationToken token)
    {
        if (view.Settings?.Visibility != VisibilityMode.Raster)
        { HldProjection.Solve(inputs, output, view, settings, scene.Bounds, token); return; }
        if (inputs.Count == 0)
        { token.ThrowIfCancellationRequested(); output.RasterRan = true; output.MultipleThreads = false; return; }
        // Same ordering and research observation boundary as HLD. Observer failures never trigger fallback.
        var ordered = VisibilityInputOrder.Native(inputs, i => i, settings);
        var originalPieces = output.Pieces.Count; var originalHiddenPoints = output.HiddenPoints;
        var originalDiagnostics = output._diagnostics.Count;
        try
        {
            token.ThrowIfCancellationRequested();
            var budget = Budget(scene, settings, "raster");
            settings.MeshEngineStarting?.Invoke();
            if (!(scene.MillimetresPerUnit > 0) || !double.IsFinite(scene.MillimetresPerUnit))
                throw new ProjectionSourceRefusal("document unit scale unavailable");
            RasterProjectionRoute.Project(ordered, output, view, settings, scene, budget, token);
            output.RasterRan = true;
        }
        catch (OperationCanceledException) { output.Reuse = DrawingReuse.NonReusable; throw; }
        catch (Exception error) when (Handles(error, settings))
        {
            if (!ReusableRefusal(error)) output.Reuse = DrawingReuse.NonReusable;
            // This also covers failure during publication or disposal of the completed temporary result.
            // Never let any experimental piece or counter survive into whole-view HLD fallback.
            while (output.Pieces.Count > originalPieces)
            {
                var index = output.Pieces.Count - 1; var piece = output.Pieces[index];
                output.Pieces.RemoveAt(index); piece.Dispose();
            }
            output.HiddenPoints = originalHiddenPoints; output.RasterRan = false; output.RasterPixel = 0;
            output.RasterTriangles = 0; output.RasterCandidates = 0; output.RasterEstimatedBytes = 0;
            while (output._diagnostics.Count > originalDiagnostics) output._diagnostics.RemoveAt(output._diagnostics.Count - 1);
            token.ThrowIfCancellationRequested();
            output._diagnostics.Add(Remark("raster", error));
            HldProjection.Solve(inputs, output, view, settings, scene.Bounds, token);
        }
    }
    /// <summary>What the Info says when another engine could not draw a view.</summary>
    internal static string Remark(string engine, Exception error) => engine + " engine: " + Reason(error) + "; used Rhino HLD for the whole view";
    /// <summary>Whether a view needs memory for triangles. For a cut alone only M2D+ does.</summary>
    internal static bool UsesMeshes(ViewRequest view) => view.Settings is { } s && s.Visibility.UsesMeshes() && (!s.CutOnly || s.Visibility == VisibilityMode.Interval);
    /// <summary>The memory a view may use. Refuses when that is too little to begin with.</summary>
    internal static long Budget(PreparedScene scene, NativeSettings settings, string engine)
    {
        var budget = settings.MeshEngineBudgetBytes;
        if (settings.InsideRhino is not null) return budget;
        if (!HostPlatform.IsolatedWorkers) budget = Math.Min(budget,
            InProcessPolicy.Budget(HostPlatform.SafeMemory()) - scene.Cost.Estimate(1) + scene.Cost.NativeHldWorkingBytes);
        return budget >= RasterPolicy.MinimumProjection(scene.Cost) ? budget
            : throw new NotSupportedException(engine + " memory admission: insufficient reserved projection budget");
    }
    internal static bool ReusableRefusal(Exception error) => error is ProjectionSourceRefusal ||
        error is AggregateException aggregate && aggregate.InnerExceptions.All(ReusableRefusal);
    internal static string Reason(Exception error) => error is AggregateException aggregate
        ? string.Join("; ", aggregate.Flatten().InnerExceptions.Select(e => e.Message).Distinct()) : error.Message;
    /// <summary>Whether a view may deal with its own failure. Not where M2D+ tries Rhino's process: <see cref="DrawingExecution"/> then hands the whole job on.</summary>
    internal static bool Handles(Exception error, NativeSettings settings) => settings.InsideRhino is null && CanFallback(error);
    /// <summary>An ordinary failure, neither cancelled nor critical.</summary>
    internal static bool CanFallback(Exception error) => error switch
    {
        AggregateException aggregate => aggregate.InnerExceptions.All(CanFallback),
        OperationCanceledException or OutOfMemoryException or StackOverflowException or AccessViolationException or
            AppDomainUnloadedException or System.Threading.ThreadAbortException or System.Runtime.InteropServices.SEHException => false,
        _ => true
    };
}
