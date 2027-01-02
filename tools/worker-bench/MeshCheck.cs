using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using M2DPlus.Core;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;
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

    /// <summary><c>mesh-check resolver label [tolerance in mm = 0.1] [--ours]</c>: our mesher, then Rhino's as Raster uses it, as the baseline.</summary>
    internal static void Run(string[] args)
    {
        var millimetres = args.Length > 3 && !args[3].StartsWith('-') ? double.Parse(args[3], CultureInfo.InvariantCulture) : IntervalPolicy.MeshMillimetres;
        using var mutex = new Mutex(false, "Local\\M2DPlusLocalModelSuiteRhino");
        try { mutex.WaitOne(); } catch (AbandonedMutexException) { }
        try
        {
            WithBreps(args[2], (breps, drawing, scale) =>
            {
                var tolerance = millimetres / scale; var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(16, Environment.ProcessorCount) };
                var bodies = Read(breps, tolerance); var at = Enumerable.Range(0, breps.Length).Where(i => bodies[i] is not null).ToArray();
                BodyData[] read = [.. at.Select(i => bodies[i]!)]; BodyMesh[] meshes = [];
                for (var run = 0; run < 2; run++)
                {
                    var clock = Stopwatch.StartNew(); meshes = BodyMesher.Mesh(read, tolerance, options);
                    Console.WriteLine(FormattableString.Invariant($"our mesher, {(run == 0 ? "first run" : "again")}: {meshes.Sum(m => m.Faces.Sum(f => f.Triangles.LongLength / 3))} triangles in {clock.Elapsed.TotalSeconds:F3} s on {options.MaxDegreeOfParallelism} threads"));
                }
                Reasons("failed", meshes.Select(m => m.Failure).OfType<string>());
                var ours = new Point3d[]?[]?[breps.Length];
                for (var k = 0; k < at.Length; k++)
                    if (meshes[k].Failure is null) ours[at[k]] = [.. meshes[k].Faces.Select(f => Array.ConvertAll(f.Triangles, c => new Point3d(f.Points[3 * c], f.Points[3 * c + 1], f.Points[3 * c + 2])))];
                if (ours.Any(o => o is not null)) Check("our mesher", breps, i => ours[i], tolerance, scale);
                if (args.Contains("--ours")) return;
                // Timed one after another, as inside Rhino. The checks mesh again in parallel: keeping all of it would take gigabytes.
                var serial = Stopwatch.StartNew(); long triangles = 0;
                foreach (var brep in breps) try { triangles += Rhinos(brep, tolerance, drawing).Sum(f => f!.LongLength / 3); } catch (NotSupportedException) { }
                Console.WriteLine(FormattableString.Invariant($"Rhino's mesher: {triangles} triangles in {serial.Elapsed.TotalSeconds:F1} s, one body after another"));
                Check("Rhino's mesher", breps, i => Rhinos(breps[i], tolerance, drawing), tolerance, scale);
            });
        }
        finally { mutex.ReleaseMutex(); }
    }

    /// <summary>Through the code Raster uses, so these are always its settings. Three points per triangle, per face.</summary>
    private static Point3d[]?[] Rhinos(Brep brep, double tolerance, double drawing)
    {
        var batch = new ProjectionBatch("check", _ => 0, [new(brep, new PreparedLeaf("check", [], brep))], ViewRequest.Parse("Top"), new Rectangle3d(Plane.WorldXY, 1, 1), drawing, .01, 1, false, long.MaxValue, default);
        try
        {
            batch.Tessellate(tolerance); var faces = new List<Point3d>[brep.Faces.Count]; for (var f = 0; f < faces.Length; f++) faces[f] = [];
            static Point3d P(RasterBuffer.Vertex v) => new(v.X, v.Y, v.Z);
            foreach (var t in batch.Triangles) faces[t.Face].AddRange([P(t.A), P(t.B), P(t.C)]);
            return [.. faces.Select(f => f.ToArray())];
        }
        finally { batch.DisposeMeshes(); }
    }

    private sealed record Found(double Off, string Where, int Short, int Extra, double MissingArea, double CrackLength, double CrackWidth, string? Error = null);

    /// <summary>Every answer here comes from Rhino: where the surface is, how large a face is. One thread per Brep.</summary>
    private static void Check(string name, Brep[] breps, Func<int, Point3d[]?[]?> mesh, double tolerance, double scale)
    {
        var found = new Found?[breps.Length];
        Parallel.For(0, breps.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(16, Environment.ProcessorCount) }, i =>
        {
            Point3d[]?[]? faces; try { faces = mesh(i); } catch (NotSupportedException error) { found[i] = new(0, "", 0, 0, 0, 0, 0, error.Message); return; }
            if (faces is not null) found[i] = One(breps[i], i, faces, tolerance, scale);
        });
        var all = found.OfType<Found>().ToArray(); var cracked = all.Where(f => f.CrackLength > 0).ToArray();
        Console.WriteLine($"{name}: checked {all.Length} of {breps.Length} bodies");
        Reasons("could not be meshed", all.Select(f => f.Error).OfType<string>());
        Console.WriteLine(FormattableString.Invariant($"  furthest from its surface: {all.Max(f => f.Off) * scale:F3} mm; bodies over the tolerance {all.Count(f => f.Off > tolerance * 1.001)}, over twice {all.Count(f => f.Off > tolerance * 2)}, over five times {all.Count(f => f.Off > tolerance * 5)}"));
        foreach (var f in all.OrderByDescending(f => f.Off).Take(3)) Console.WriteLine("    " + f.Where);
        Console.WriteLine(FormattableString.Invariant($"  faces with too little area {all.Sum(f => f.Short)}, with too much {all.Sum(f => f.Extra)}; missing in all {all.Sum(f => f.MissingArea) * scale * scale:F1} mm2"));
        Console.WriteLine(FormattableString.Invariant($"  closed bodies {breps.Count(b => b.IsSolid)}, with open sides {cracked.Length}, {cracked.Sum(f => f.CrackLength) * scale / 1000:F2} m in all, widest crack {all.Max(f => f.CrackWidth) * scale:F4} mm; bodies with a crack over the tolerance {all.Count(f => f.CrackWidth > tolerance)}"));
    }

    private static Found One(Brep brep, int index, Point3d[]?[] faces, double tolerance, double scale)
    {
        const int Most = 150; // triangles asked per face
        double worst = 0, missing = 0; var where = ""; int low = 0, high = 0;
        for (var f = 0; f < faces.Length; f++)
        {
            var corners = faces[f]!; var face = brep.Faces[f]; var surface = face.UnderlyingSurface(); using var single = face.DuplicateFace(false); var random = new Random(f);
            int count = corners.Length / 3; double area = 0;
            for (var t = 0; t < count; t++) area += Vector3d.CrossProduct(corners[3 * t + 1] - corners[3 * t], corners[3 * t + 2] - corners[3 * t]).Length / 2;
            for (var k = 0; k < Math.Min(count, Most); k++)
            {
                var t = count <= Most ? k : random.Next(count); Point3d a = corners[3 * t], b = corners[3 * t + 1], c = corners[3 * t + 2];
                foreach (var q in new[] { (a + b + c) / 3, (a + b) / 2, (b + c) / 2, (a + c) / 2, a })
                {
                    var off = surface.ClosestPoint(q, out var u, out var v) ? q.DistanceTo(surface.PointAt(u, v)) : double.MaxValue;
                    // A single search can stop at the wrong place. Ask the face itself before believing it.
                    if (off > tolerance) off = Math.Min(off, q.DistanceTo(single.ClosestPoint(q)));
                    if (off > worst) { worst = off; var box = face.GetBoundingBox(true).Diagonal * scale; where = FormattableString.Invariant($"{off * scale:F3} mm: body {index} face {f}, {box.X:F0} x {box.Y:F0} x {box.Z:F0} mm, degree {surface.Degree(0)} x {surface.Degree(1)}, {face.Loops.Sum(l => l.Trims.Count)} trims, {count} triangles"); }
                }
            }
            using var mass = AreaMassProperties.Compute(single, true, false, false, false);
            if (mass is null) continue;
            // Chords cut off a strip along the sides, and facets a part of every curve.
            var allowed = 3 * tolerance * single.Edges.Sum(e => e.GetLength()) + mass.Area * .001; var difference = Math.Abs(mass.Area) - area;
            if (difference > allowed) { low++; missing += difference; } else if (-difference > allowed) high++;
        }
        var (length, width) = brep.IsSolid ? Cracks(faces, 1e-6 / scale) : (0, 0);
        return new(worst, where, low, high, missing, length, width);
    }

    /// <summary>Sides that no other triangle shares, in a body that should have none. The width is the distance to the nearest other such side.</summary>
    private static (double Length, double Width) Cracks(Point3d[]?[] faces, double same)
    {
        // Each point gets the number of an earlier one in its own cell or a neighbouring cell.
        var cells = new Dictionary<(long, long, long), int>(); var points = new List<Point3d>(); var sides = new Dictionary<(int, int), int>();
        int Number(Point3d p)
        {
            long x = (long)Math.Floor(p.X / same / 2), y = (long)Math.Floor(p.Y / same / 2), z = (long)Math.Floor(p.Z / same / 2);
            if (cells.TryGetValue((x, y, z), out var known)) return known;
            for (var dx = -1; dx <= 1; dx++) for (var dy = -1; dy <= 1; dy++) for (var dz = -1; dz <= 1; dz++)
                if (cells.TryGetValue((x + dx, y + dy, z + dz), out known) && points[known].DistanceTo(p) <= same) return cells[(x, y, z)] = known;
            points.Add(p); return cells[(x, y, z)] = points.Count - 1;
        }
        foreach (var corners in faces)
            for (var t = 0; t < corners!.Length; t += 3)
            {
                int a = Number(corners[t]), b = Number(corners[t + 1]), c = Number(corners[t + 2]);
                foreach (var (p, q) in new[] { (a, b), (b, c), (c, a) }) if (p != q) { var key = p < q ? (p, q) : (q, p); sides[key] = sides.GetValueOrDefault(key) + 1; }
            }
        var open = sides.Where(s => s.Value % 2 == 1).Select(s => new Line(points[s.Key.Item1], points[s.Key.Item2])).ToArray();
        double width = 0; var step = Math.Max(1, open.Length / 400); // enough to find the widest place without comparing all with all
        for (var i = 0; i < open.Length; i += step)
        {
            var middle = open[i].PointAt(.5); var nearest = double.MaxValue;
            for (var j = 0; j < open.Length; j++) if (j != i) nearest = Math.Min(nearest, open[j].DistanceTo(middle, true));
            if (nearest < double.MaxValue) width = Math.Max(width, nearest);
        }
        return (open.Sum(l => l.Length), width);
    }

    internal static BodyData?[] Read(Brep[] breps, double tolerance)
    {
        var clock = Stopwatch.StartNew(); var reasons = new List<string>();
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

    private static void WithBreps(string label, Action<Brep[], double, double> work) =>
        WithScene(label, (scene, _, scale) => work([.. scene.Prepare(default).Select(p => p.Geometry).OfType<Brep>()], scene.Tolerance, scale));

    /// <summary>The scene the engine sees, its document, and millimetres per unit.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void WithScene(string label, Action<PreparedScene, RhinoDoc, double> work)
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
        using var lease = capture.Accept();
        work(lease.Value, doc, scale);
    }
}
