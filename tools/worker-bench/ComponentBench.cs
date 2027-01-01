using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Environment = System.Environment;

/// <summary>What a user waits for: the real component on a real model, from a change to the new output.
/// <c>component-bench resolver label view worker-directory output.json [--edits=3] [--settings=visibility=m2d] [--view-request=archived-cut.json]</c></summary>
internal static class ComponentBench
{
    private static readonly Guid Grasshopper = new("b45a29b1-4343-4035-989e-044e8580d9cf");

    internal static void Run(string[] args)
    {
        if (Environment.GetEnvironmentVariable("M2D_RHINO_TESTS") != "1") throw new InvalidOperationException("Set M2D_RHINO_TESTS=1");
        string label = args[2], view = args[3], workers = Path.GetFullPath(args[4]), output = args[5];
        if (File.Exists(output)) throw new IOException("Preserve existing evidence; choose a new output file");
        string Option(string name, string or) => args.FirstOrDefault(a => a.StartsWith("--" + name + "=", StringComparison.Ordinal))?[(name.Length + 3)..] ?? or;
        // The shared pool reads this once, when the component first draws.
        Environment.SetEnvironmentVariable("M2DPLUS_WORKER_DIRECTORY", workers);
        var gha = Path.Combine(AppContext.BaseDirectory, "M2DPlus.Grasshopper.gha");
        System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            var path = name.Name == "M2DPlus.Grasshopper" ? gha : Path.Combine(@"C:\Program Files\Rhino 8\Plug-ins\Grasshopper", name.Name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };
        using var mutex = new Mutex(false, "Local\\M2DPlusLocalModelSuiteRhino");
        try { mutex.WaitOne(); } catch (AbandonedMutexException) { }
        try { Measure(label, view, gha, output, int.Parse(Option("edits", "3"), CultureInfo.InvariantCulture), Option("settings", "visibility=" + IntervalPolicy.Key).Replace(';', '\n'), Option("view-request", "")); }
        finally { mutex.ReleaseMutex(); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Measure(string label, string view, string gha, string output, int edits, string settings, string archived)
    {
        var root = Environment.GetEnvironmentVariable("M2D_MODELS") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3", "m2d-plus-models");
        using var core = new Rhino.Runtime.InProcess.RhinoCore(["/nosplash", "/notemplate"], Rhino.Runtime.InProcess.WindowStyle.NoWindow);
        using var doc = RhinoDoc.OpenHeadless(RasterBench.Model(root, label)) ?? throw new IOException("Cannot open " + label);
        RhinoDoc.ActiveDoc = doc;
        if (!Rhino.PlugIns.PlugIn.LoadPlugIn(Grasshopper)) throw new InvalidOperationException("Grasshopper did not load");
        Draw(doc, label, view, gha, output, edits, settings, archived);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Draw(RhinoDoc doc, string label, string view, string gha, string output, int edits, string settings, string archived)
    {
        GH_Document.EnableSolutions = true;
        using var gh = new GH_Document { Enabled = true };
        var component = (GH_Component)Activator.CreateInstance(Assembly.LoadFrom(gha).GetType("M2DPlus.Grasshopper.DrawingComponent", true)!)!;
        object? Field(string name) => component.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(component);
        gh.AddObject(component, false);
        var drawn = View(doc, view, archived);
        ((Param_GenericObject)component.Params.Input[1]).PersistentData.Append(drawn);
        ((Param_String)component.Params.Input[3]).PersistentData.Append(new GH_String(settings));
        var (moved, step) = Edit(doc, drawn is GH_Box { Value: var box } ? box : null); var runs = new List<object>();
        using var process = Process.GetCurrentProcess();
        long Private() { process.Refresh(); return process.PrivateMemorySize64; }
        void Wait(string what, Action change)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var before = Private(); var solves = (int)Field("_solveCount")!; using var memory = new RasterBench.MemorySample();
            var clock = Stopwatch.StartNew(); double longest = 0; var pauses = GC.GetTotalPauseDuration();
            change();
            var turn = Stopwatch.GetTimestamp();
            while ((int)Field("_solveCount")! < solves + 2 || Field("_drawing") is null && Field("_error") is null)
            {
                RhinoApp.Wait(); System.Windows.Forms.Application.DoEvents();
                if (gh.ScheduleDelay >= 0) gh.NewSolution(false, GH_SolutionMode.Silent);
                if (clock.Elapsed.TotalMinutes > 10) throw new TimeoutException(component.Message);
                Thread.Sleep(1);
                // The whole turn: a garbage collection often starts while this thread sleeps, and holds it too.
                var now = Stopwatch.GetTimestamp(); longest = Math.Max(longest, Stopwatch.GetElapsedTime(turn, now).TotalSeconds); turn = now;
            }
            var seconds = clock.Elapsed.TotalSeconds; var collecting = (GC.GetTotalPauseDuration() - pauses).TotalSeconds; memory.Stop();
            if (Field("_error") is string error) throw new InvalidOperationException(error);
            var drawing = ((DrawingBatch)Field("_drawing")!).Views.Single();
            if (drawing.Error is not null) throw new InvalidOperationException(drawing.Error);
            var outputs = component.Params.Output.Sum(o => o.VolatileDataCount); var timing = (string)Field("_timing")!;
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); var after = Private();
            runs.Add(new { what, seconds, longestFreeze = longest, collecting, drawing.Realization, drawing.EngineSummary, pieces = drawing.Items.Count, regions = drawing.Regions.Count, outputs, timing,
                phases = drawing.Phases.Seconds, privateBefore = before, privatePeak = memory.PeakPrivate, privateAfter = after, drawing.Diagnostics });
            Console.WriteLine(FormattableString.Invariant($"{label}/{view} {what}: {seconds:F2} s; longest freeze {longest:F2} s, collecting {collecting:F2} s; {drawing.Realization}; {drawing.Items.Count} pieces; private MB {before >> 20} -> peak {memory.PeakPrivate >> 20} -> {after >> 20}"));
            Console.WriteLine("   " + timing);
            Console.WriteLine("   " + string.Join(", ", drawing.Phases.Seconds.Where(p => p.Value >= .01).Select(p => FormattableString.Invariant($"{p.Key} {p.Value:F2}"))));
        }
        try
        {
            Wait("first", () => gh.NewSolution(true, GH_SolutionMode.Silent));
            for (var i = 0; i < edits; i++)
                Wait("edit", () =>
                {
                    if (doc.Objects.Transform(moved, step, true) == Guid.Empty) throw new InvalidOperationException("edit failed");
                    ((DocumentWatch)Field("_watch")!).VerifyHostState(); // headless documents raise no events
                });
            File.WriteAllText(output, JsonSerializer.Serialize(new { label, view, settings, Fingerprint = WorkerCodec.Fingerprint(), Processors = Environment.ProcessorCount, Utc = DateTime.UtcNow, runs },
                new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { component.RemovedFromDocument(gh); SceneCache.Shared.Clear(); }
    }

    /// <summary>The object to move and how far, always the same. In a section one that is cut: another may leave the drawing as it is.</summary>
    internal static (Guid Moved, Transform Step) Edit(RhinoDoc doc, Box? section)
    {
        var bodies = doc.Objects.GetObjectList(ObjectType.Brep | ObjectType.Extrusion).Where(o => SceneCapture.IsDrawable(doc, o)).Select(o => o.Id).Order().ToArray();
        var extent = BoundingBox.Empty;
        foreach (var id in bodies) extent.Union(doc.Objects.FindId(id).Geometry.GetBoundingBox(false));
        if (section is { } box)
            bodies = [.. bodies.Where(id =>
            {
                var at = doc.Objects.FindId(id).Geometry.GetBoundingBox(box.Plane);
                return at.Min.Z < box.Z.Max - 1 && at.Max.Z > box.Z.Max + 1 && box.X.IncludesParameter(at.Center.X) && box.Y.IncludesParameter(at.Center.Y);
            })];
        return (bodies[bodies.Length / 2], Transform.Translation(Vector3d.XAxis * (extent.Diagonal.Length * .01)));
    }

    private static IGH_Goo View(RhinoDoc doc, string name, string archived)
    {
        var request = RasterBench.ReadView(doc, name, archived.Length == 0 ? null : archived);
        if (request.Error is not null) throw new InvalidOperationException(request.Error);
        if (archived.Length != 0) // the same volume as a box: cut by its front face
            return request.Cut is { Crop: { } crop, SourceDepth: double depth } ? new GH_Box(new Box(crop.Plane, crop.X, crop.Y, new Interval(-depth, 0)))
                : throw new NotSupportedException("An archived view needs a cut, a crop and a depth");
        if (name == "jh-iso") return new GH_Vector(new Vector3d(-11200, 13400, -2300));
        if (name == "jh-top") return new GH_String("Top");
        if (name == "jh-plan")
        {
            var bounds = BoundingBox.Empty;
            foreach (var obj in doc.Objects.GetObjectList(ObjectType.AnyObject)) if (SceneCapture.IsDrawable(doc, obj)) bounds.Union(obj.Geometry.GetBoundingBox(false));
            return new GH_Box(new Box(Plane.WorldXY, new Interval(bounds.Min.X, bounds.Max.X), new Interval(bounds.Min.Y, bounds.Max.Y), new Interval(-100, 1600)));
        }
        return request.ObjectId != Guid.Empty ? new GH_Brep { ReferenceID = request.ObjectId } : new GH_String(name);
    }
}
