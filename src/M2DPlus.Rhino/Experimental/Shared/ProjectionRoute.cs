using M2DPlus.Core;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Rhino.Experimental.IntervalVisibility;
using M2DPlus.Rhino.Experimental.RasterVisibility;
using M2DPlus.Rhino.Services;

namespace M2DPlus.Rhino.Experimental.Shared;

/// <summary>Sends a complete prepared registration batch to the engine the view asks for. Raster and M2D+ draw the whole
/// view or none of it: on refusal, ordinary failure or too little memory the whole batch goes to HLD with a grey remark.</summary>
internal static class ProjectionRoute
{
    internal static void Solve(IReadOnlyList<VisibilityInput> inputs, ViewDrawing output, ViewRequest view,
        NativeSettings settings, PreparedScene scene, CancellationToken token)
    {
        if (view.Settings?.Visibility.UsesMeshes() != true)
        { HldProjection.Solve(inputs, output, view, settings, scene.Bounds, token); return; }
        var interval = view.Settings.Visibility == VisibilityMode.Interval;
        var engine = interval ? IntervalPolicy.Label : "raster";
        void Ran()
        {
            if (interval) output.Report = output.Report with { Route = IntervalPolicy.Name };
            else output.RasterRan = true;
        }
        if (inputs.Count == 0)
        { token.ThrowIfCancellationRequested(); Ran(); output.MultipleThreads = false; return; }
        // Same ordering and research observation boundary as HLD. Observer failures never trigger fallback.
        var ordered = VisibilityInputOrder.Native(inputs, i => i, settings);
        var originalPieces = output.Pieces.Count; var originalHiddenPoints = output.HiddenPoints;
        var originalDiagnostics = output._diagnostics.Count; var originalReport = output.Report;
        try
        {
            token.ThrowIfCancellationRequested();
            var budget = settings.MeshEngineBudgetBytes;
            if (settings.InsideRhino is null)
            {
                if (!HostPlatform.IsolatedWorkers) budget = Math.Min(budget,
                    InProcessPolicy.Budget(HostPlatform.SafeMemory()) - scene.Cost.Estimate(1) + scene.Cost.NativeHldWorkingBytes);
                if (budget < RasterPolicy.MinimumProjection(scene.Cost))
                    throw new NotSupportedException(engine + " memory admission: insufficient reserved projection budget");
            }
            if (view.Cut is not null || budget <= DrawingGeometry.Reservation) scene.SectionVerdicts.ReleaseGeometry();
            settings.MeshEngineStarting?.Invoke();
            if (!(scene.MillimetresPerUnit > 0) || !double.IsFinite(scene.MillimetresPerUnit))
                throw new ProjectionSourceRefusal("document unit scale unavailable");
            if (interval) IntervalProjectionRoute.Project(ordered, output, view, settings, scene, budget, token);
            else RasterProjectionRoute.Project(ordered, output, view, settings, scene, budget, token);
            Ran();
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
            output.Report = originalReport;
            while (output._diagnostics.Count > originalDiagnostics) output._diagnostics.RemoveAt(output._diagnostics.Count - 1);
            token.ThrowIfCancellationRequested();
            output._diagnostics.Add(engine + " engine: " + Reason(error) + "; used Rhino HLD for the whole view");
            scene.SectionVerdicts.ReleaseGeometry();
            HldProjection.Solve(inputs, output, view, settings, scene.Bounds, token);
        }
    }
    private static bool ReusableRefusal(Exception error) => error is ProjectionSourceRefusal ||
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
