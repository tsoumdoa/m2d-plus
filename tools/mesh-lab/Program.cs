using System.Diagnostics;
using System.Globalization;
using M2DPlus.Core.Experimental.SurfaceMeshing;

// mesh-lab <bodies file> [tolerance in mm = 0.1] [threads = all] [check] [body=<index>] [runs=<count = 6>] [outlines=<file> [view=<name>]]
// check looks at every triangle and every face with code that shares nothing with the mesher.
// outlines compares our outlines with Rhino's, which the bench writes with outline-export.
var plain = args.Where(a => a != "check" && !a.Contains('=')).ToArray();
var (scale, bodies) = BodyFile.Read(plain[0]);
var tolerance = (plain.Length > 1 ? double.Parse(plain[1], CultureInfo.InvariantCulture) : .1) / scale;
var options = new ParallelOptions { MaxDegreeOfParallelism = plain.Length > 2 ? int.Parse(plain[2], CultureInfo.InvariantCulture) : Environment.ProcessorCount };
var only = args.FirstOrDefault(a => a.StartsWith("body=")) is { } text ? int.Parse(text[5..], CultureInfo.InvariantCulture) : -1;
if (only >= 0) bodies = [bodies[only]];
static string Text(FormattableString s) => FormattableString.Invariant(s);

BodyMesh[] meshes = []; var times = new List<double>();
var runs = args.FirstOrDefault(a => a.StartsWith("runs=")) is { } many ? int.Parse(many[5..], CultureInfo.InvariantCulture) : 6;
for (var run = 0; run < runs; run++) // the first ones compile the code
{
    var clock = Stopwatch.StartNew(); meshes = BodyMesher.Mesh(bodies, tolerance, options); times.Add(clock.Elapsed.TotalSeconds);
}
Console.WriteLine(Text($"{bodies.Length} bodies, {bodies.Sum(b => b.Faces.Length)} faces: {meshes.Sum(m => m.Faces.Sum(f => f.Triangles.LongLength / 3))} triangles on {options.MaxDegreeOfParallelism} threads in {string.Join(", ", times.Select(t => Text($"{t:F3}")))} s"));
// The same for every number of threads and every runtime.
using (var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256))
{
    foreach (var face in meshes.SelectMany(m => m.Faces)) { hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(face.Points.AsSpan())); hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(face.Triangles.AsSpan())); }
    Console.WriteLine($"  .NET {Environment.Version}, result {Convert.ToHexString(hash.GetHashAndReset())[..16]}");
}
foreach (var group in meshes.Select((m, i) => (m.Failure, Index: i)).Where(m => m.Failure is not null).GroupBy(m => m.Failure).OrderByDescending(g => g.Count()))
    Console.WriteLine($"  {group.Count()} bodies failed: {group.Key} ({string.Join(" ", group.Take(12).Select(m => m.Index))})");
if (args.FirstOrDefault(a => a.StartsWith("outlines=")) is { } rhino)
{
    Outlines.Run(rhino[9..], bodies, meshes, scale, .1 * tolerance, tolerance, options, args.FirstOrDefault(a => a.StartsWith("view="))?[5..], runs);
    return;
}
if (!args.Contains("check")) return;

var faces = bodies.SelectMany((b, i) => meshes[i].Faces.Select((m, f) => (Body: i, Face: f, Mesh: m))).ToArray();
var seen = new Check.Face[faces.Length]; var ways = new (double Missing, double Extra)[faces.Length];
Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(Enumerable.Range(0, faces.Length), System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering), options, i => { var (b, f, m) = faces[i]; ways[i] = Check.BothWays(bodies[b].Faces[f], m, tolerance); seen[i] = Check.Look(bodies[b], b, f, m, tolerance); });
var far = seen.Where(f => f.Deviation > 1.02 * tolerance).OrderByDescending(f => f.Deviation).ToArray();
Console.WriteLine(Text($"deviation: worst {seen.Max(f => f.Deviation) * scale:F4} mm, {far.Length} faces over the tolerance; worst corner {seen.Max(f => f.Corner) * scale:F4} mm"));
foreach (var f in far.Take(15)) Console.WriteLine(Text($"  body {f.Body} face {f.Index}: {f.Deviation * scale:F4} mm, corner {f.Corner * scale:F4} mm, {f.Triangles} triangles"));
foreach (var (what, off) in new (string, Func<int, double>)[] { ("missing", i => ways[i].Missing), ("extra", i => ways[i].Extra) })
{
    var order = Enumerable.Range(0, faces.Length).OrderByDescending(off).ToArray();
    Console.WriteLine(Text($"{what}: worst {off(order[0]) * scale:F4} mm, {order.Count(i => off(i) > 1.02 * tolerance)} faces over the tolerance"));
    foreach (var i in order.TakeWhile(i => off(i) > 1.02 * tolerance).Take(6)) Console.WriteLine(Text($"  body {faces[i].Body} face {faces[i].Face}: {off(i) * scale:F4} mm"));
}
// A chord can cut off at most the tolerance along the boundary, and a curved face shrinks a little.
var area = seen.Where(f => Math.Abs(f.Area - f.TrueArea) > .02 * f.TrueArea + tolerance * f.Around).OrderByDescending(f => Math.Abs(f.Area - f.TrueArea)).ToArray();
Console.WriteLine(Text($"area: {seen.Sum(f => f.Area) * scale * scale * 1e-6:F4} of {seen.Sum(f => f.TrueArea) * scale * scale * 1e-6:F4} m2, {area.Length} faces look wrong; {seen.Count(f => f.Triangles == 0)} faces without triangles"));
foreach (var f in area.Take(15)) Console.WriteLine(Text($"  body {f.Body} face {f.Index}: {f.Area * scale * scale:F3} of {f.TrueArea * scale * scale:F3} mm2, around {f.Around * scale:F2} mm, {f.Triangles} triangles"));
// Sides without a partner: where a point of one face lies on a side of its neighbour there is no gap. Where the model's own edges are
// loose, the gap is as wide as there. Anything else is a crack.
var closed = ParallelEnumerable.Range(0, bodies.Length).WithDegreeOfParallelism(Math.Clamp(options.MaxDegreeOfParallelism, 1, 512)).Where(i => meshes[i].Failure is null && Check.Closed(bodies[i])).Select(i => (Body: i, Crack: Check.Cracks(meshes[i])))
    .Select(c => (c.Body, c.Crack.Sides, c.Crack.Gap, Loose: c.Crack.Gap > .001 * tolerance ? Check.Loose(bodies[c.Body], tolerance) : 0)).ToArray();
var gaps = closed.Where(c => c.Gap > .001 * tolerance).OrderByDescending(c => c.Gap).ToArray();
var cracks = gaps.Where(c => c.Loose < .5 * tolerance || c.Gap > c.Loose + tolerance).ToArray();
Console.WriteLine($"cracks: {cracks.Length} of {closed.Length} closed bodies; {gaps.Length - cracks.Length} more have a gap where the model has one; {closed.Count(c => c.Sides > 0 && c.Gap <= .001 * tolerance)} more have touching sides that do not match");
foreach (var c in cracks.Take(15)) Console.WriteLine(Text($"  body {c.Body}: {c.Sides} open sides, gap {c.Gap * scale:F5} mm, in the model {c.Loose * scale:F5} mm"));
foreach (var c in gaps.Except(cracks).Take(3)) Console.WriteLine(Text($"  in the model: body {c.Body}: gap {c.Gap * scale:F5} mm, edges loose by {c.Loose * scale:F5} mm"));
foreach (var f in seen.OrderByDescending(f => f.Triangles).Take(8)) Console.WriteLine(Text($"  most triangles: body {f.Body} face {f.Index}: {f.Triangles}, area {f.TrueArea * scale * scale:F1} mm2, degree {bodies[f.Body].Faces[f.Index].Surface.DegreeU}x{bodies[f.Body].Faces[f.Index].Surface.DegreeV}, points {bodies[f.Body].Faces[f.Index].Surface.CountU}x{bodies[f.Body].Faces[f.Index].Surface.CountV}"));
