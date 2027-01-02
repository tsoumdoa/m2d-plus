using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Environment = System.Environment;

/// <summary>Everything a drawing publishes, in order: the placed drawing that the preview and Bake read, and the Grasshopper outputs with their
/// paths. Two builds publish the same when these lines are equal. Times, memory and where a view was drawn are left out.
/// <c>output-digest resolver worker-directory new-folder [--engines=hld,raster,m2d,pipes]</c> draws the small fixtures with the real component.</summary>
internal static partial class OutputDigest
{
    private static readonly string[] Models = ["column_through_slab", "block_nested_mirrored", "points_with_occluder", "sections/region_branches", "sections/section_styles",
        "features/section-styles", "features/cut-topology", "features/curves-points", "features/curved-steel", "features/units-coords-ft", "small/small-t0.001-mm-o1000000"];

    internal static void Run(string[] args)
    {
        string workers = Path.GetFullPath(args[2]), folder = Path.GetFullPath(args[3]);
        var engines = args.FirstOrDefault(a => a.StartsWith("--engines=", StringComparison.Ordinal))?[10..].Split(',') ?? ["hld", "raster", IntervalPolicy.Key];
        Directory.CreateDirectory(folder);
        foreach (var engine in engines) if (File.Exists(FileOf(folder, engine))) throw new IOException("Preserve existing evidence; choose a new output folder");
        ComponentBench.WithComponent(workers, gha => Draw(gha, engines, folder));
    }
    private static string FileOf(string folder, string engine) => Path.Combine(folder, engine + ".txt");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Draw(string gha, string[] engines, string folder)
    {
        GH_Document.EnableSolutions = true;
        foreach (var engine in engines)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew(); var drawings = 0;
            foreach (var model in Models)
            {
                using var doc = Open(Path.GetFullPath(Path.Combine("tests", "fixtures", model + ".3dm")));
                RhinoDoc.ActiveDoc = doc;
                using var gh = new GH_Document { Enabled = true };
                var component = ComponentBench.Create(gha, gh); var extent = BoundingBox.Empty; var moving = new List<Guid>();
                foreach (var o in doc.Objects.GetObjectList(ObjectType.AnyObject))
                    if (SceneCapture.IsDrawable(doc, o)) { extent.Union(o.Geometry.GetBoundingBox(true)); moving.Add(o.Id); }
                // From above, from a corner and a section through the middle, each in its own worker.
                var (size, middle) = (extent.Diagonal, extent.Center);
                var section = new Plane(middle, Vector3d.XAxis, Vector3d.ZAxis); double half = size.Length * .6;
                var views = ((Param_GenericObject)component.Params.Input[1]).PersistentData;
                views.Append(new GH_String("Top")); views.Append(new GH_Vector(new Vector3d(-1, 1.3, -.8)));
                views.Append(new GH_Box(new Box(section, new Interval(-half, half), new Interval(-half, half), new Interval(-half, 0))));
                string beyond = FormattableString.Invariant($"beyond = {size.Length * .3:R}"), least = FormattableString.Invariant($"min visible = {size.Length * .05:R}");
                var turned = new Plane(new Point3d(size.Length * 3, size.Length, 0), new Vector3d(1, .5, 0), Vector3d.ZAxis);
                void Case(string what, string settings, Plane? target = null, Action? edit = null)
                {
                    var text = (Param_String)component.Params.Input[3]; text.PersistentData.Clear(); text.PersistentData.Append(new GH_String($"visibility = {engine}\n{settings}"));
                    var planes = (Param_Plane)component.Params.Input[2]; planes.PersistentData.Clear(); if (target is { } plane) planes.PersistentData.Append(new GH_Plane(plane));
                    ComponentBench.Publish(gh, component, () =>
                    {
                        edit?.Invoke(); text.ExpireSolution(false); planes.ExpireSolution(false); gh.NewSolution(false, GH_SolutionMode.Silent);
                        if (engine is "hld" or "pipes") ComponentBench.SingleThreadedHld(component); // Pipes hands what it cannot do on to HLD
                    });
                    Append(FileOf(folder, engine), $"{model}: {what}", component); drawings++;
                }
                try
                {
                    Case("defaults", "");
                    Case("by object, fading", "tree = object\nfade = on");
                    Case("by layer, beyond", "tree = layer\nfade = on\n" + beyond);
                    Case("min visible", least);
                    Case("beyond, min visible, merged", $"{beyond}\n{least}\ncuts = merge");
                    Case("merged, colour", "cuts = merge\nhatch = colour");
                    Case("turned target", beyond + "\nweights = layers", turned);
                    Case("hidden off", $"hidden = off\n{beyond}\n{least}");
                    Case("hidden off, turned target", "hidden = off\nhatch = black", turned);
                    Case("moved", beyond + "\nhidden = off", turned, () =>
                    {
                        if (doc.Objects.Transform(moving[moving.Count / 2], Transform.Translation(Vector3d.XAxis * (size.Length * .01)), true) == Guid.Empty) throw new InvalidOperationException("edit failed");
                        ComponentBench.Watch(component)?.VerifyHostState(); // headless documents raise no events
                    });
                }
                finally { component.RemovedFromDocument(gh); SceneCache.Shared.Clear(); }
            }
            Console.WriteLine(FormattableString.Invariant($"{engine}: {drawings} drawings in {clock.Elapsed.TotalSeconds:F0} s; {Hash(Published(File.ReadLines(FileOf(folder, engine))))}"));
        }
    }

    // Rhino does not open a file while another Rhino reads it.
    private static RhinoDoc Open(string file)
    {
        for (var i = 0; i < 20; i++) { if (RhinoDoc.OpenHeadless(file) is { } doc) return doc; Thread.Sleep(250); }
        throw new IOException("Cannot open " + file);
    }

    // How the solve proved a region: its area and where its edges came from. The preview, Bake and the outputs read neither, so the printed digest leaves them out.
    private const string Evidence = "  cut ";
    private static string Published(IEnumerable<string> lines) => string.Join("\n", lines.Where(l => !l.StartsWith(Evidence, StringComparison.Ordinal)));

    /// <summary>Adds what the component has published to a text file and prints one digest for the drawing and one for the outputs.</summary>
    internal static void Append(string file, string title, GH_Component component)
    {
        var batch = ComponentBench.Drawing(component) ?? throw new InvalidOperationException("Nothing was published");
        var lines = batch.Views.SelectMany(Drawing).ToArray();
        string drawing = Published(lines), outputs = string.Join("\n", Outputs(component));
        File.AppendAllText(file, $"## {title}\n{string.Join("\n", lines)}\n{outputs}\n");
        Console.WriteLine($"{title}: {batch.Views.Sum(v => v.Items.Count)} pieces, {batch.Views.Sum(v => v.Regions.Count)} regions; drawing {Hash(drawing)[..16]}, outputs {Hash(outputs)[..16]}");
    }

    private static IEnumerable<string> Drawing(ViewDrawing view)
    {
        static string Path(int[] path) => string.Join(';', path);
        yield return FormattableString.Invariant($"view {view.Name} error={view.Error} frame={Frame(view.Frame)} {view.Reuse} tolerance={view.Tolerance:R} min visible={view.MinVisible:R}/{view.IgnoredObjects}/{view.IgnoredPieces}") +
            $" counts={view.HiddenPoints},{view.DuplicateSegments},{view.ProjectingSegments},{view.EmptyNativeSlots},{view.ZeroLengthNativeSegments},{view.ToleranceDroppedPieces},{view.UncertainSectionComponents} report={JsonSerializer.Serialize(view.Report)}";
        foreach (var p in view.Items)
            yield return FormattableString.Invariant($"{p.Class}/{p.SolvedClass} {p.SourceIdentity} {p.SourceItem} {Path(p.SourcePath)} profile={p.Profile} intensity={p.Intensity:R} depths={p.Depths.Minimum:R}/{p.Depths.Maximum:R}") +
                FormattableString.Invariant($" layer={p.SourceWidth:R}/{p.SourceColour:x8}/{p.SourceLayer} key={Hash(p.GeometricKey)[..16]} depth={Geometry(p.DepthGeometry)}");
        foreach (var r in view.Regions)
        {
            yield return $"region {r.Region.Id} {r.Region.Status} {r.Region.Uncertainty} {r.SourceItem} {Path(r.SourcePath)} of={string.Join(',', r.Region.SourceIds)} style={JsonSerializer.Serialize(r.Region.Style)} hatch={Geometry(r.Region.Hatch)}";
            foreach (var loop in r.Region.Loops) yield return $"  loop {(loop.IsHole ? "hole" : "outer")} {Geometry(loop.Curve)}";
            yield return FormattableString.Invariant($"{Evidence}area={r.Region.Area:R} edges={string.Join(' ', r.Region.Loops.Select(l => string.Join(',', l.Edges.Select(e => e.Origin + "/" + Geometry(e.Curve)))))}");
        }
        foreach (var line in view.Diagnostics.Where(Lasting)) yield return "note " + line;
    }

    private static IEnumerable<string> Outputs(GH_Component component)
    {
        foreach (var output in component.Params.Output)
            foreach (var path in output.VolatileData.Paths)
                foreach (var item in output.VolatileData.get_Branch(path))
                    yield return $"{output.NickName} {path} " + item switch
                    {
                        null => "null", GH_Curve c => Geometry(c.Value), GH_String s => Numbers().Replace(string.Join(" | ", s.Value.Split('\n').SelectMany(l => l.Split("; ")).Where(Lasting)), "#"),
                        GH_Point p => FormattableString.Invariant($"{p.Value.X:R},{p.Value.Y:R},{p.Value.Z:R}"), GH_Rectangle r => Frame(r.Value),
                        GH_Hatch h => $"{Geometry(h.Value)} {h.Pattern.Name} " + string.Join(' ', h.Pattern.Lines.Select(l => FormattableString.Invariant($"{l.Angle:R}/{l.Base}/{l.Offset}/{string.Join(',', l.Segments)}"))),
                        _ => throw new NotSupportedException(item.GetType().Name)
                    };
        foreach (var level in Enum.GetValues<GH_RuntimeMessageLevel>())
            foreach (var message in component.RuntimeMessages(level)) yield return $"{level} {Numbers().Replace(message, "#")}";
    }
    /// <summary>Not a time, nor how, where or by which build a view was drawn.</summary>
    private static bool Lasting(string line) => line.Length > 1 && !DrawingPresentation.ExecutionDiagnostic(line) && !line.Contains(" ms") &&
        !line.StartsWith("Phases:", StringComparison.Ordinal) && !line.StartsWith("fingerprint=", StringComparison.Ordinal);
    private static string Frame(Rectangle3d r) => FormattableString.Invariant($"{r.Plane.Origin.X:R},{r.Plane.Origin.Y:R},{r.Plane.Origin.Z:R}/{r.Plane.XAxis.X:R},{r.Plane.XAxis.Y:R},{r.Plane.XAxis.Z:R}/{r.Plane.YAxis.X:R},{r.Plane.YAxis.Y:R},{r.Plane.YAxis.Z:R}/{r.X.Min:R},{r.X.Max:R}/{r.Y.Min:R},{r.Y.Max:R}");
    private static string Geometry(GeometryBase? geometry) => geometry is null ? "none" : geometry.GetType().Name + ":" + GeometryFingerprint.Compute(geometry)[..16];
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    [GeneratedRegex("[0-9][0-9.,]*")] private static partial Regex Numbers();
}
