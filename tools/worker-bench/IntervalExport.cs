using M2DPlus.Rhino.Experimental.IntervalVisibility;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.Geometry;

/// <summary><c>m2d-bench … --export</c>: what the engine is given for a view, and again after one object moved, for <c>tools/interval-lab</c>.
/// The files hold model geometry and stay outside git.</summary>
internal static class IntervalExport
{
    internal static void Run(RhinoDoc doc, ViewRequest view, string folder, long memoryBytes)
    {
        using var cache = new SceneCache(); using var watch = new DocumentWatch(doc);
        var (moved, step) = ComponentBench.Edit(doc, view.Cut is { Crop: { } crop, SourceDepth: double depth } ? new Box(crop.Plane, crop.X, crop.Y, new Interval(-depth, 0)) : null);
        Draw("first");
        if (doc.Objects.Transform(moved, step, true) == Guid.Empty) throw new InvalidOperationException("edit failed");
        watch.VerifyHostState(); // headless documents raise no events
        Draw("edit");

        void Draw(string name)
        {
            using var capture = new SceneCapture(doc, watch, null, cache, view.ObjectId == Guid.Empty ? null : new HashSet<Guid> { view.ObjectId }, null, _ => [view]);
            while (!capture.Step(TimeSpan.FromSeconds(30))) { }
            using var lease = capture.Accept(); var scene = lease.Value; var path = Path.Combine(folder, name + ".bin");
            // When a mesh does not fit, the engine is asked again with a coarser one. The last time is the one that is drawn.
            IntervalProjection.Given = (triangles, lines, tolerance) => SolveFile.Write(path, triangles, lines, tolerance);
            try
            {
                using var batch = NativeDrawing.SolveBorrowedAsync(scene, new(scene.Revision, "m2d-bench", name, 0), [view],
                    new() { IsWorker = true, Scheduler = new(memoryBytes) }, default, null).GetAwaiter().GetResult();
                var drawing = batch.Views.Single();
                if (drawing.Error is not null || !drawing.IntervalRan) throw new InvalidDataException("M2D+ did not draw this view: " + drawing.Info);
                Console.WriteLine($"{name}: {drawing.Items.Count} pieces; {path}: {new FileInfo(path).Length >> 20} MiB");
            }
            finally { IntervalProjection.Given = null; }
        }
    }
}
