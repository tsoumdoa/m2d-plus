using System.Diagnostics;
using System.Text.Json;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Rhino.Experimental.IntervalVisibility;
using M2DPlus.Rhino.Services;
using Rhino.Geometry;

internal static class EditBench
{
    internal static void Run(PreparedScene scene, ViewRequest view, string folder, int repeats)
    {
        if (view.Cut is not null) throw new ArgumentException("Use an uncut view");
        var tolerance = view.Settings?.Tolerance ?? scene.Tolerance; // as the component draws, not the document's own
        var frame = view.Resolve(scene.Bounds, tolerance);
        var inputs = scene.Prepare(default).Select(p => new VisibilityInput(p.Geometry, p)).ToArray();
        var bodies = inputs.Select((p, i) => (p, i)).Where(x => x.p.Geometry is Brep).ToArray();
        var index = bodies[bodies.Length / 2].i;
        var original = inputs[index];
        var store = new DrawingGeometry();
        var budget = RasterPolicy.ProjectionEstimate(scene.Cost);
        var runs = new List<object>();
        string[] Draw(string mode, DrawingGeometry? cache)
        {
            var hits = cache?.Hits ?? 0;
            var phases = new PhaseTimings();
            var timer = Stopwatch.StartNew();
            using var result = IntervalProjection.Solve(inputs, view, frame, tolerance, scene.AngleTolerance,
                scene.MillimetresPerUnit, 16, false, budget, phases, default, cache);
            var ms = timer.Elapsed.TotalMilliseconds;
            var reused = (cache?.Hits ?? 0) - hits;
            var cells = cache?.Cells?.Hits ?? 0;
            var keys = result.Drawing.Items.Select(p => p.SourceIdentity + "/" + p.Class + "/" + p.GeometricKey).ToArray();
            Console.WriteLine($"{mode} {ms:F1}ms bodies={reused}/{bodies.Length} cells={cells} pieces={keys.Length}");
            runs.Add(new { mode, ms, reused, cells, pieces = keys.Length, result.Triangles, result.MeshTolerance, phases.Seconds });
            return keys;
        }
        var cold = Draw("cold", store);
        if (!cold.SequenceEqual(Draw("repeat", store))) throw new InvalidDataException("Repeat changed");
        for (int i = 0; i < repeats; i++)
        {
            using var moved = original.Geometry.Duplicate();
            var translation = Transform.Translation(frame.Plane.XAxis * (scene.Bounds.Diagonal.Length * .01 * (i + 1)));
            if (!moved.Transform(translation)) throw new InvalidOperationException("Edit failed");
            inputs[index] = new VisibilityInput(moved, original.Source with { Geometry = moved,
                DefinitionKey = GeometryFingerprint.Compute(moved), Placement = Transform.Identity });
            string[] full, incremental;
            if (i % 2 == 0) { full = Draw("full", null); incremental = Draw("edit", store); }
            else { incremental = Draw("edit", store); full = Draw("full", null); }
            if (!full.SequenceEqual(incremental)) throw new InvalidDataException("Edited output changed");
            if (cold.SequenceEqual(full)) throw new InvalidDataException("Edit did not affect output");
        }
        File.WriteAllText(Path.Combine(folder, "edits.json"), JsonSerializer.Serialize(new { bodies = bodies.Length, runs }));
    }
}
