using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text.Json;
using M2DPlus.Core;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Measurements;
using M2DPlus.Rhino.Services;
using M2DPlus.Rhino.Experimental.Shared;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Environment = System.Environment;

/// <summary>One view drawn by M2D+, Raster and HLD through the product route: times, memory and pictures.
/// <c>m2d-bench resolver label view new-output-folder [--repeats=3] [--no-hld]</c>, one view per process so that peaks stay apart.</summary>
internal static class IntervalBench
{
    private sealed record Run(string Engine, bool NativeParallel, double WholeDrawingSeconds, double ProjectionSeconds, IReadOnlyDictionary<string, double> Phases,
        long PeakPrivateBytes, long PrivateBytesBefore, long PeakWorkingSetBytes);

    internal static void Bench(string[] args)
    {
        if (Environment.GetEnvironmentVariable("M2D_RHINO_TESTS") != "1") throw new InvalidOperationException("Set M2D_RHINO_TESTS=1");
        string label = args[2], viewName = args[3], folder = Path.GetFullPath(args[4]);
        if (Directory.Exists(folder) || File.Exists(folder)) throw new IOException("Preserve existing evidence; choose a new output folder");
        var repeats = int.Parse(args.FirstOrDefault(a => a.StartsWith("--repeats=", StringComparison.Ordinal))?[10..] ?? "3", CultureInfo.InvariantCulture);
        if (repeats < 1) throw new ArgumentOutOfRangeException(nameof(repeats));
        var root = Environment.GetEnvironmentVariable("M2D_MODELS") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3", "m2d-plus-models");
        var model = RasterBench.Model(root, label); Directory.CreateDirectory(folder);
        using var mutex = new Mutex(false, "Local\\M2DPlusLocalModelSuiteRhino");
        Console.WriteLine("Waiting for shared model-suite timing mutex");
        try { mutex.WaitOne(); } catch (AbandonedMutexException) { }
        var request = args.FirstOrDefault(a => a.StartsWith("--view-request=", StringComparison.Ordinal))?[15..];
        var only = args.Contains("--m2d-only");
        try { Measure(model, label, viewName, request, folder, repeats, !only && !args.Contains("--no-hld"), !only, args.Contains("--proxy"), args.Contains("--edits"), args.Contains("--export")); }
        catch (Exception error) { Write(Path.Combine(folder, "failure.json"), new { label, viewName, Error = error.ToString() }); throw; }
        finally { mutex.ReleaseMutex(); }
    }

    private static void Measure(string model, string label, string viewName, string? viewRequest, string folder, int repeats, bool withHld, bool withRaster, bool proxy, bool edits, bool export)
    {
        using var core = new Rhino.Runtime.InProcess.RhinoCore(["/nosplash", "/notemplate"], Rhino.Runtime.InProcess.WindowStyle.NoWindow);
        using var doc = RhinoDoc.OpenHeadless(model) ?? throw new IOException("Cannot open model label " + label);
        var scale = RhinoMath.UnitScale(doc.ModelUnitSystem, UnitSystem.Millimeters);
        var units = doc.ModelUnitSystem switch
        { UnitSystem.Millimeters => DocumentUnits.Millimetres, UnitSystem.Meters => DocumentUnits.Metres, UnitSystem.Feet => DocumentUnits.Feet, _ => throw new NotSupportedException("Benchmark document units") };
        var view = RasterBench.ReadView(doc, viewName, viewRequest);
        if (view.Error is not null) throw new InvalidOperationException(view.Error);
        if (label == "owner-2" && viewName == "Plan A" && view.Cut is null) throw new InvalidDataException("Plan A must resolve as an authored cut");
        var extent = BoundingBox.Empty;
        foreach (var obj in doc.Objects.GetObjectList(ObjectType.AnyObject))
            if (SceneCapture.IsDrawable(doc, obj)) extent.Union(obj.Geometry.GetBoundingBox(false));
        ViewRequest With(string engine)
        {
            var text = $"visibility={engine}\nhidden=on\ntangents=off\nseams=off\nbeyond=off\nmin visible=0\nfarclip=noline";
            if (view.Cut?.SourceDepth is double depth) text += "\ndepth=" + depth.ToString("R", CultureInfo.InvariantCulture);
            var resolved = Settings.Resolve([new(viewName, viewName, view.Kind, view.Cut is not null, extent.Diagonal.Length,
                doc.ModelAbsoluteTolerance, view.Cut?.SourceDepth)], [[text]], units);
            return resolved.HasErrors ? throw new InvalidOperationException(string.Join("; ", resolved.Diagnostics)) : view with { Settings = resolved.Views[0] };
        }
        var clock = Stopwatch.StartNew();
        var request = With(IntervalPolicy.Key); // Capture depends on the view's volume, not on its engine.
        using var cache = new SceneCache(); using var watch = new DocumentWatch(doc);
        using var capture = new SceneCapture(doc, watch, null, cache, view.ObjectId == Guid.Empty ? null : new HashSet<Guid> { view.ObjectId }, null, _ => [request]);
        while (!capture.Step(TimeSpan.FromSeconds(30))) { }
        using var lease = capture.Accept(); var scene = lease.Value; var captureSeconds = clock.Elapsed.TotalSeconds;
        scene.Prepare(default); // Preparation is shared by every engine, so it is not charged to the first.
        var plan = WorkerMemoryPolicy.Size(scene.Cost, 1, 1, WorkerMachineMemory.Read(), extra: RasterPolicy.WorkerExtra(scene.Cost));
        if (plan.Refusal is not null) throw new InvalidOperationException(plan.Refusal);
        if (edits)
        {
            EditBench.Run(scene, request, folder, repeats);
            return;
        }
        if (export)
        {
            IntervalExport.Run(doc, request, folder, plan.CapBytes);
            return;
        }
        if (proxy)
        {
            if (view.Cut is not null) throw new ArgumentException("A cut changes the mesh. Use an uncut view.");
            var inputs = scene.Prepare(default).Select(p => new VisibilityInput(p.Geometry, p)).ToArray();
            ProxyBench.Run(inputs, request, scene.Bounds, scene.Tolerance, scale, plan.CapBytes, repeats, folder);
            return;
        }

        var runs = new List<Run>(); var drawings = new List<(string Engine, ViewDrawing Drawing)>();
        try
        {
            // The new engine first, HLD last: each peak includes whatever Rhino kept from the runs before it.
            foreach (var (name, engine, parallel, count) in new[] { (IntervalPolicy.Label, IntervalPolicy.Key, true, repeats),
                (IntervalPolicy.Label + " in-process", IntervalPolicy.Key, false, repeats), ("Raster", "raster", true, withRaster ? repeats : 0), ("Rhino HLD", "hld", true, withHld ? 1 : 0) })
            {
                string[]? lines = null;
                scene.GeometryStore?.Clear(); // Without the meshes that the run before it kept.
                for (var i = 0; i < count; i++)
                {
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    using var process = Process.GetCurrentProcess(); var before = process.PrivateMemorySize64;
                    using var memory = new RasterBench.MemorySample(); clock.Restart();
                    var identity = new RequestIdentity(scene.Revision, "m2d-bench", name, i);
                    var batch = (parallel ? NativeDrawing.SolveBorrowedAsync(scene, identity, [With(engine)], new() { IsWorker = true, Scheduler = new(plan.CapBytes) }, default, null)
                        : DrawingExecution.SolveBorrowedAsync(scene, identity, [With(engine)], new(), default, null)).GetAwaiter().GetResult();
                    var seconds = clock.Elapsed.TotalSeconds; memory.Stop(); var drawing = batch.Views.Single();
                    var phases = drawing.Phases.Seconds;
                    var projection = phases.Where(p => p.Key.StartsWith(IntervalPolicy.Label + " ", StringComparison.Ordinal) || p.Key.StartsWith("native ", StringComparison.Ordinal) || p.Key == "raster visibility").Sum(p => p.Value);
                    runs.Add(new(name, parallel, seconds, projection, new Dictionary<string, double>(phases), memory.PeakPrivate, before, memory.PeakWorking));
                    Console.WriteLine(FormattableString.Invariant($"{label}/{viewName} {name}: drawing {seconds:F3} s, projection {projection:F3} s; ") +
                        string.Join(", ", phases.Where(p => p.Key.StartsWith(IntervalPolicy.Label, StringComparison.Ordinal)).Select(p => FormattableString.Invariant($"{p.Key} {p.Value:F3}"))));
                    // A silent fallback would time HLD under another name, and a job handed on a worker.
                    var ran = engine == "hld" ? drawing.NativeCalls > 0 : engine == "raster" ? drawing.RasterRan : drawing.IntervalRan && drawing.Realization == (parallel ? "isolated worker" : "host process");
                    if (drawing.Error is not null || !ran) { var info = drawing.Info; batch.Dispose(); throw new InvalidDataException(name + " did not draw this view: " + info); }
                    if (engine == IntervalPolicy.Key)
                    {
                        var now = drawing.Items.Select(p => p.Class + " " + p.SourceIdentity + " " + p.GeometricKey).ToArray();
                        if (lines is not null && !lines.SequenceEqual(now)) { batch.Dispose(); throw new InvalidDataException("Repeat runs differ"); }
                        lines = now;
                        if (i == 0)
                        {
                            var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", now)));
                            File.WriteAllText(Path.Combine(folder, parallel ? "worker.sha256" : "host.sha256"), Convert.ToHexString(digest));
                        }
                    }
                    if (i == 0 && name != IntervalPolicy.Label + " in-process") drawings.Add((name, drawing)); else batch.Dispose();
                }
            }
            var hld = drawings.FirstOrDefault(d => d.Engine == "Rhino HLD").Drawing;
            using var reference = hld is null ? null : RasterBench.Millimetres(hld, scale);
            object? Against(ViewDrawing drawing)
            {
                if (reference is null || drawing == hld) return null;
                using var own = RasterBench.Millimetres(drawing, scale); var c = DrawingComparison.Compare(own, reference);
                return new { c.WrongVisibleMm, c.WrongVisiblePercent, c.WrongHiddenMm, c.WrongHiddenPercent };
            }
            Write(Path.Combine(folder, "result.json"), new
            {
                Label = label, View = viewName, scene.Cost, CaptureSeconds = captureSeconds, plan.CapBytes, Policy = IntervalPolicy.Identity,
                Fingerprint = WorkerCodec.Fingerprint(), Processors = Environment.ProcessorCount, Utc = DateTime.UtcNow, Runs = runs,
                Note = "Against HLD is a difference, not an error: HLD has its own mistakes.",
                Drawings = drawings.Select(d => new { d.Engine, Pieces = d.Drawing.Items.Count, AgainstHld = Against(d.Drawing), Diagnostics = d.Drawing.Diagnostics }).ToArray()
            });
            Picture(Path.Combine(folder, "visible.png"), drawings, hidden: false);
            Picture(Path.Combine(folder, "with-hidden.png"), drawings, hidden: true);
        }
        finally { foreach (var (_, drawing) in drawings) drawing.Dispose(); }
    }

    /// <summary>The drawings side by side at one scale: visible lines black, hidden lines light blue.</summary>
    private static void Picture(string path, List<(string Engine, ViewDrawing Drawing)> drawings, bool hidden)
    {
        const int Width = 2400, Height = 1900, Margin = 60, Title = 90;
        if (drawings.Count == 0) return; // only in-process runs were asked for
        var toFrame = Transform.PlaneToPlane(drawings[0].Drawing.Frame.Plane, Plane.WorldXY);
        var curves = drawings.Select(d => d.Drawing.Items.Where(p => hidden || p.Class != LineClass.Hidden).OrderByDescending(p => p.Class == LineClass.Hidden)
            .Select(p => (Geometry: p.CopyGeometry(), Hidden: p.Class == LineClass.Hidden)).ToArray()).ToArray();
        try
        {
            var box = BoundingBox.Empty;
            foreach (var (geometry, _) in curves.SelectMany(c => c)) box.Union(geometry.GetBoundingBox(toFrame));
            if (!box.IsValid) return;
            using var bitmap = new Bitmap(Width * drawings.Count, Height + Title); using var graphics = Graphics.FromImage(bitmap);
            graphics.Clear(Color.White); graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var factor = Math.Min((Width - 2 * Margin) / Math.Max(1e-9, box.Diagonal.X), (Height - 2 * Margin) / Math.Max(1e-9, box.Diagonal.Y));
            using var black = new Pen(Color.Black, 1.2f); using var blue = new Pen(Color.FromArgb(150, 185, 215), 1); using var font = new System.Drawing.Font("Segoe UI", 28);
            for (var d = 0; d < drawings.Count; d++)
            {
                graphics.DrawString(drawings[d].Engine, font, Brushes.Black, d * Width + Margin, 20);
                foreach (var (geometry, isHidden) in curves[d])
                {
                    if (geometry is not Curve curve) continue;
                    var count = curve.IsLinear() ? 1 : Math.Clamp((int)(curve.GetLength() * factor / 3), 2, 4096);
                    var points = Enumerable.Range(0, count + 1).Select(i =>
                    {
                        var p = curve.PointAt(curve.Domain.ParameterAt(i / (double)count)); p.Transform(toFrame);
                        return new PointF((float)(d * Width + Margin + (p.X - box.Min.X) * factor), (float)(Title + Height - Margin - (p.Y - box.Min.Y) * factor));
                    }).ToArray();
                    graphics.DrawLines(isHidden ? blue : black, points);
                }
            }
            bitmap.Save(path, ImageFormat.Png);
        }
        finally { foreach (var (geometry, _) in curves.SelectMany(c => c)) geometry.Dispose(); }
    }
    private static void Write(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
}
