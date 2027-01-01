using System.Runtime.CompilerServices;
using M2DPlus.Core;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.SurfaceMeshing;
using M2DPlus.Rhino.Experimental.Shared;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.Geometry;
using Environment = System.Environment;

/// <summary>Our own mesher against the real faces. See the bench README.</summary>
internal static class MeshCheck
{
    /// <summary><c>mesh-export resolver label file</c>: the Breps the engine sees, for <c>tools/mesh-lab</c>.</summary>
    internal static void Export(string[] args)
    {
        var path = Path.GetFullPath(args[3]); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WithBreps(args[2], (breps, _, scale) =>
        {
            var tolerance = IntervalPolicy.MeshMillimetres / scale; var bodies = Read(breps, tolerance);
            Compare(breps, bodies, tolerance, scale);
            BodyFile.Write(path + ".part", scale, [.. bodies.OfType<BodyData>()]);
            File.Move(path + ".part", path, true); // Nobody ever reads half a file.
            Console.WriteLine($"wrote {path}: {new FileInfo(path).Length / 1048576.0:F1} MiB");
        });
    }

    private static BodyData?[] Read(Brep[] breps, double tolerance)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew(); var reasons = new List<string>();
        var bodies = breps.Select(b => { var body = BrepReader.Read(b, tolerance, out var reason); if (reason is not null) reasons.Add(reason); return body; }).ToArray();
        Console.WriteLine(FormattableString.Invariant($"read {bodies.Count(b => b is not null)} of {breps.Length} bodies with {breps.Sum(b => b.Faces.Count)} faces in {clock.Elapsed.TotalSeconds:F3} s, one after another"));
        Reasons("could not be read", reasons);
        return bodies;
    }
    /// <summary>What was read against the Breps themselves. One thread per Brep.</summary>
    private static void Compare(Brep[] breps, BodyData?[] bodies, double tolerance, double scale)
    {
        var found = new (double Surface, double Trim, List<string> Broken)[breps.Length];
        Parallel.For(0, breps.Length, i => { if (bodies[i] is { } body) found[i] = ReadBack.Compare(breps[i], body); });
        var trims = found.Select((f, i) => (f.Trim, i)).OrderByDescending(f => f.Trim).Take(3).Select(f => FormattableString.Invariant($"{f.Trim * scale:G3} (body {f.i})"));
        Console.WriteLine(FormattableString.Invariant($"reading: surfaces off by at most {found.Max(f => f.Surface) * scale:G3} mm; {found.Count(f => f.Trim > tolerance / 10)} bodies with a trim further from its edge than the edge allows, or the model has it, plus {tolerance * scale / 10:G3} mm, worst in mm: {string.Join(", ", trims)}"));
        Reasons("break a rule", found.Where(f => f.Broken is not null).SelectMany(f => f.Broken.Distinct()));
    }
    private static void Reasons(string what, IEnumerable<string> reasons)
    { foreach (var group in reasons.GroupBy(r => r).OrderByDescending(g => g.Count())) Console.WriteLine($"  {group.Count()} bodies {what}: {group.Key}"); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WithBreps(string label, Action<Brep[], double, double> work)
    {
        if (Environment.GetEnvironmentVariable("M2D_RHINO_TESTS") != "1") throw new InvalidOperationException("Set M2D_RHINO_TESTS=1");
        var root = Environment.GetEnvironmentVariable("M2D_MODELS") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3", "m2d-plus-models");
        using var core = new Rhino.Runtime.InProcess.RhinoCore(["/nosplash", "/notemplate"], Rhino.Runtime.InProcess.WindowStyle.NoWindow);
        using var doc = RhinoDoc.OpenHeadless(RasterBench.Model(root, label)) ?? throw new IOException("Cannot open model label " + label);
        var scale = RhinoMath.UnitScale(doc.ModelUnitSystem, UnitSystem.Millimeters);
        var view = RasterBench.ReadView(doc, label == "japanese-house-v2" ? "jh-iso" : "Top");
        var units = doc.ModelUnitSystem switch { UnitSystem.Millimeters => DocumentUnits.Millimetres, UnitSystem.Meters => DocumentUnits.Metres, _ => throw new NotSupportedException("Document units") };
        var request = view with { Settings = Settings.Resolve([new(view.Name, view.Name, view.Kind, false, 1e5, doc.ModelAbsoluteTolerance, null)], [["visibility=" + IntervalPolicy.Key]], units).Views[0] };
        using var cache = new SceneCache(); using var watch = new DocumentWatch(doc);
        using var capture = new SceneCapture(doc, watch, null, cache, null, null, _ => [request]);
        while (!capture.Step(TimeSpan.FromSeconds(30))) { }
        using var lease = capture.Accept(); var scene = lease.Value;
        work([.. scene.Prepare(default).Select(p => p.Geometry).OfType<Brep>()], scene.Tolerance, scale);
    }
}
