using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;

// interval-lab <file of a view> [file of the same view after one object moved] [threads=16] [runs=7]
// Times the engine alone on what it was given. With two files every run draws the first and then the second with the cells it kept.
var files = args.Where(a => !a.Contains('=')).ToArray();
int Option(string name, int or) => args.FirstOrDefault(a => a.StartsWith(name + "=", StringComparison.Ordinal)) is { } text ? int.Parse(text[(name.Length + 1)..], CultureInfo.InvariantCulture) : or;
int threads = Option("threads", 16), runs = Option("runs", 7);
static string Text(FormattableString s) => FormattableString.Invariant(s);
var views = files.Select(SolveFile.Read).ToArray();
GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
using var process = Process.GetCurrentProcess(); var held = process.PrivateMemorySize64;

var first = new Runs("first drawing"); var again = new Runs("after the edit"); var kept = 0;
for (var run = 0; run < runs; run++)
{
    var cache = files.Length > 1 ? new IntervalEngine.CellCache() : null;
    first.Solve(views[0], threads, cache);
    if (run == 0) { process.Refresh(); first.Peak = process.PeakPagedMemorySize64 - held; }
    if (cache is null) continue;
    again.Solve(views[1], threads, cache); kept = cache.Hits;
}
Console.WriteLine(Text($".NET {Environment.Version}, {threads} threads"));
Print(first, views[0]);
if (files.Length > 1) { Print(again, views[1]); Console.WriteLine($"  {kept} cells kept"); }

static void Print(Runs r, (RasterBuffer.Triangle[] Triangles, IntervalLine[] Lines, double) view)
{
    var order = r.Seconds.Order().ToArray(); var result = r.Result!;
    Console.WriteLine(Text($"{r.Name}: median {order[order.Length / 2]:F3} s of {string.Join(" ", r.Seconds.Select(s => Text($"{s:F3}")))}; {view.Triangles.Length} triangles, {view.Lines.Length} lines, {result.Cells} cells, {result.Pieces.Length} pieces"));
    Console.WriteLine(Text($"  pieces {r.Hash}; counted {result.EstimatedBytes / 1048576.0:F1} MiB, allocated {r.Allocated / 1048576.0:F1} MiB{(r.Peak > 0 ? Text($", process grew by {r.Peak / 1048576.0:F1} MiB in the first run") : "")}"));
}

internal sealed class Runs(string name)
{
    internal readonly string Name = name; internal readonly List<double> Seconds = [];
    internal IntervalResult? Result; internal string Hash = ""; internal long Allocated, Peak;

    internal void Solve((RasterBuffer.Triangle[] Triangles, IntervalLine[] Lines, double Tolerance) view, int threads, IntervalEngine.CellCache? cache)
    {
        Result = null; GC.Collect(); // no garbage of the run before
        var bytes = GC.GetTotalAllocatedBytes(true); var clock = Stopwatch.StartNew();
        Result = IntervalEngine.Solve(view.Triangles, view.Lines, view.Tolerance, threads, cache: cache);
        Seconds.Add(clock.Elapsed.TotalSeconds); Allocated = GC.GetTotalAllocatedBytes(true) - bytes;
        var hash = Digest(Result.Pieces); if (Hash.Length > 0 && Hash != hash) throw new InvalidDataException("Two runs of the same view differ");
        Hash = hash;
    }

    /// <summary>Of every bit of every piece, in order. The same for every number of threads and every runtime.</summary>
    private static string Digest(IntervalPiece[] pieces)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var p in pieces) hash.AppendData(MemoryMarshal.AsBytes<long>([p.Line, p.Visible ? 1 : 0, BitConverter.DoubleToInt64Bits(p.From), BitConverter.DoubleToInt64Bits(p.To)]));
        return Convert.ToHexString(hash.GetHashAndReset())[..16];
    }
}
