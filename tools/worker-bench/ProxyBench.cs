using System.Diagnostics;
using System.Text.Json;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Rhino.Experimental.Shared;
using M2DPlus.Rhino.Services;
using Rhino.Geometry;
using static M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer;

// A fixed prepared scene, one mesh tolerance. No live objects, section reuse or inter-process transport.
internal static class ProxyBench
{
    internal static void Run(VisibilityInput[] inputs, ViewRequest view, BoundingBox bounds, double tolerance,
        double scale, long budget, int repeats, string folder)
    {
        var mesh = IntervalPolicy.MeshTolerance(tolerance, scale);
        Triangle[] Build(Rectangle3d frame, VisibilityInput[] source, int step = 0)
        {
            var batch = new ProjectionBatch(IntervalPolicy.Label, RasterPolicy.MeshBytes, source, view,
                frame, tolerance, .01, 1, false, budget, default);
            try { batch.Tessellate(mesh, step); return batch.Triangles; }
            finally { batch.DisposeMeshes(); }
        }

        var clock = Stopwatch.StartNew();
        var world = Build(new Rectangle3d(Plane.WorldXY, 1, 1), inputs);
        var cold = clock.Elapsed.TotalMilliseconds;
        var bytes = world.LongLength * System.Runtime.CompilerServices.Unsafe.SizeOf<Triangle>();
        if (2 * bytes + RasterPolicy.MeshBytes(world.Length) > budget) throw new InvalidOperationException("Proxy exceeds budget");
        var runs = new List<object>();
        var sample = inputs.Where((_, i) => (i + 1) % IntervalPolicy.SampleStep == 0).ToArray();
        foreach (var name in new[] { "Top", "Front", "SW" })
        {
            var frame = ViewRequest.Parse(name).Resolve(bounds, tolerance);
            var transform = Transform.PlaneToPlane(frame.Plane, Plane.WorldXY);
            Vertex Local(Vertex v)
            {
                var p = new Point3d(v.X, v.Y, v.Z);
                p.Transform(transform);
                return new(p.X, p.Y, p.Z);
            }
            for (var run = 0; run < repeats; run++)
            {
                Triangle[] direct = [], reused = [];
                double fresh = 0, prior = 0, once = 0;
                void Previous()
                {
                    clock.Restart();
                    if (sample.Length > 0) Build(frame, sample);
                    var before = clock.Elapsed.TotalMilliseconds;
                    direct = Build(frame, inputs);
                    prior = clock.Elapsed.TotalMilliseconds;
                    fresh = prior - before;
                }
                void Candidate()
                {
                    clock.Restart();
                    reused = Build(frame, inputs, IntervalPolicy.SampleStep);
                    once = clock.Elapsed.TotalMilliseconds;
                }
                if (run % 2 == 0) { Previous(); Candidate(); } else { Candidate(); Previous(); }
                if (!direct.AsSpan().SequenceEqual(reused)) throw new InvalidDataException($"Sample changed {name}");
                clock.Restart();
                var replay = new Triangle[world.Length];
                for (var i = 0; i < world.Length; i++)
                {
                    ref readonly var t = ref world[i];
                    replay[i] = new(Local(t.A), Local(t.B), Local(t.C), t.Face);
                }
                var cached = clock.Elapsed.TotalMilliseconds;
                if (!direct.AsSpan().SequenceEqual(replay)) throw new InvalidDataException($"Triangles or face IDs changed in {name}");
                Console.WriteLine($"{name} prior {prior:F1} ms once {once:F1} ms fresh {fresh:F1} ms replay {cached:F1} ms");
                runs.Add(new { name, run, prior, once, fresh, cached });
            }
        }
        File.WriteAllText(Path.Combine(folder, "proxy.json"), JsonSerializer.Serialize(new
        { cold, bytes, triangles = world.Length, mesh, runs }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
