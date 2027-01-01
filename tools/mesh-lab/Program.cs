using System.Diagnostics;
using System.Globalization;
using M2DPlus.Core.Experimental.SurfaceMeshing;

// mesh-lab <bodies file> [tolerance in mm = 0.1] [threads = all]
var (scale, bodies) = BodyFile.Read(args[0]);
var tolerance = (args.Length > 1 ? double.Parse(args[1], CultureInfo.InvariantCulture) : .1) / scale;
var options = new ParallelOptions { MaxDegreeOfParallelism = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : Environment.ProcessorCount };
BodyMesher.Mesh(bodies, tolerance, options); // compiles the code
var clock = Stopwatch.StartNew(); var meshes = BodyMesher.Mesh(bodies, tolerance, options); clock.Stop();
Console.WriteLine(FormattableString.Invariant($"{bodies.Length} bodies, {bodies.Sum(b => b.Faces.Length)} faces: {meshes.Sum(m => m.Faces.Sum(f => f.Triangles.LongLength / 3))} triangles in {clock.Elapsed.TotalSeconds:F3} s on {options.MaxDegreeOfParallelism} threads"));
foreach (var group in meshes.Where(m => m.Failure is not null).GroupBy(m => m.Failure).OrderByDescending(g => g.Count())) Console.WriteLine($"  {group.Count()} bodies failed: {group.Key}");
