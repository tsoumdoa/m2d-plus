using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>
/// Triangles that lie within a tolerance of every face. Neighbouring faces use the same points along their common edge, so no gap
/// opens between them. The result does not depend on the number of threads.
///
/// Four rounds, each spread over the threads: which edge ends meet in each body, the grid of each face, the points of each
/// edge (fine enough for both its faces), and the triangles of each face.
/// </summary>
public static class BodyMesher
{
    /// <param name="tolerance">The furthest a triangle may lie from the surface it stands for.</param>
    /// <param name="options">Threads and cancellation.</param>
    /// <param name="counted">Told the index and triangle count of each finished body, from any thread. What it throws stops the work.</param>
    /// <returns>One result per body, in order. Bad geometry is a <see cref="BodyMesh.Failure"/>, never an exception.</returns>
    public static BodyMesh[] Mesh(IReadOnlyList<BodyData> bodies, double tolerance, ParallelOptions options, Action<int, long>? counted = null)
    {
        if (!(tolerance > 0) || !double.IsFinite(tolerance)) throw new ArgumentOutOfRangeException(nameof(tolerance));
        var crew = new Crew(tolerance, options);
        var work = new BodyWork[bodies.Count];
        crew.Run(bodies.Count, (_, i) => work[i] = new(bodies[i], tolerance));

        var faces = Parts(work, w => w.Body.Faces.Length);
        crew.Run(faces.Count, (tools, i) => faces[i].Try(() => { var (w, f) = faces[i]; w.Grids[f] = tools.Grids.Make(w.Body.Faces[f]); }));
        foreach (var w in work) w.Settle();

        var edges = Parts(work, w => w.Body.Edges.Length);
        crew.Run(edges.Count, (tools, i) => edges[i].Try(() => tools.Edges.Sample(edges[i].Body, edges[i].Index)));
        foreach (var w in work) w.Settle();

        faces = Parts(work, w => w.Body.Faces.Length);
        // The largest first, so that no thread is left alone with one at the end.
        faces.Sort((a, b) => b.Body.Size(b.Index).CompareTo(a.Body.Size(a.Index)) is var order && order != 0 ? order : a.Number.CompareTo(b.Number));
        crew.Run(faces.Count, (tools, i) =>
        {
            var (w, f) = faces[i];
            faces[i].Try(() => w.Meshes[f] = tools.Faces.Make(w, f, options.CancellationToken));
            if (Interlocked.Increment(ref w.Finished) < w.Meshes.Length) return;
            w.Settle();
            if (w.Failure is null) counted?.Invoke(w.Number, w.Meshes.Sum(m => m.Triangles.LongLength / 3));
        });
        return [.. work.Select(w => w.Failure is null ? new BodyMesh(w.Meshes) : new BodyMesh([], w.Failure))];
    }

    private static List<Part> Parts(BodyWork[] work, Func<BodyWork, int> count)
    {
        var parts = new List<Part>();
        for (var b = 0; b < work.Length; b++)
        {
            work[b].Number = b;
            if (work[b].Failure is not null) continue;
            var n = count(work[b]);
            work[b].Problems = new string?[n];
            for (var i = 0; i < n; i++) parts.Add(new(work[b], i, parts.Count));
        }
        return parts;
    }

    /// <summary>One face or edge of a body.</summary>
    private readonly record struct Part(BodyWork Body, int Index, int Number)
    {
        public void Deconstruct(out BodyWork body, out int index) => (body, index) = (Body, Index);

        internal void Try(Action action)
        {
            try { action(); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Body.Problems[Index] = BodyWork.Reason(e); }
        }
    }

    /// <summary>What one thread reuses from one piece of work to the next.</summary>
    private sealed class Tools(double tolerance)
    {
        internal readonly FaceGridMaker Grids = new(tolerance);
        internal readonly EdgeSampler Edges = new(tolerance);
        internal readonly FaceMesher Faces = new(tolerance);
    }

    private sealed class Crew(double tolerance, ParallelOptions options)
    {
        private readonly ConcurrentBag<Tools> _tools = [];

        /// <summary>Hands out the work one piece at a time, in order.</summary>
        internal void Run(int count, Action<Tools, int> action)
        {
            var threads = Math.Min(count, options.MaxDegreeOfParallelism > 0 ? options.MaxDegreeOfParallelism : Environment.ProcessorCount);
            options.CancellationToken.ThrowIfCancellationRequested();
            if (threads == 0) return;
            var next = -1;
            try
            {
                Parallel.For(0, threads, options, (_, loop) =>
                {
                    if (!_tools.TryTake(out var tools)) tools = new(tolerance);
                    for (int i; !loop.ShouldExitCurrentIteration && (i = Interlocked.Increment(ref next)) < count;)
                    {
                        options.CancellationToken.ThrowIfCancellationRequested();
                        action(tools, i);
                    }
                    _tools.Add(tools);
                });
            }
            catch (AggregateException e)
            {
                // What a caller's own code threw should reach the caller as it was.
                ExceptionDispatchInfo.Throw(e.Flatten().InnerExceptions[0]);
            }
        }
    }
}

/// <summary>One body and what is known about it so far.</summary>
internal sealed class BodyWork
{
    internal readonly BodyData Body;
    internal int Number, Finished;
    internal string? Failure;
    /// <summary>What went wrong with each face or edge in this round.</summary>
    internal string?[] Problems = [];

    /// <summary>Where each edge starts and ends, two per edge. Ends that meet are in exactly the same place.</summary>
    internal readonly Vec[] Ends = [];
    /// <summary>The trims of edge e are Uses[FirstUse[e]] up to Uses[FirstUse[e + 1]].</summary>
    internal readonly int[] FirstUse = [];
    internal readonly (int Face, TrimData Trim)[] Uses = [];

    internal readonly FaceGrid[] Grids = [];
    /// <summary>Cuts of each edge: its parameters and the points there.</summary>
    internal readonly double[][] Cuts = [];
    internal readonly Vec[][] Points = [];
    internal readonly FaceMesh[] Meshes = [];

    internal static string Reason(Exception e) => e is BadGeometry ? e.Message : "unexpected: " + e.GetType().Name;

    internal BodyWork(BodyData body, double tolerance)
    {
        Body = body;
        try
        {
            int edges = body.Edges.Length, faces = body.Faces.Length;
            Grids = new FaceGrid[faces]; Meshes = new FaceMesh[faces]; Cuts = new double[edges][]; Points = new Vec[edges][];
            FirstUse = new int[edges + 1]; Ends = new Vec[2 * edges];
            foreach (var edge in body.Edges) Check(edge.Curve, 3);
            foreach (var face in body.Faces)
            {
                var s = face.Surface;
                Spline.Check(s.DegreeU, s.CountU, s.KnotsU); Spline.Check(s.DegreeV, s.CountV, s.KnotsV);
                if (s.Points.Length != 4 * s.CountU * s.CountV) throw new BadGeometry("a surface has the wrong number of points");
                Check(s.Points, 4);
                if (face.Loops.Length == 0) throw new BadGeometry("a face has no boundary");
                foreach (var loop in face.Loops) foreach (var trim in loop)
                {
                    Check(trim.Curve, 2);
                    if (trim.Edge >= edges) throw new BadGeometry("a trim has no edge");
                    if (trim.Edge >= 0) FirstUse[trim.Edge + 1]++;
                }
            }
            for (var e = 0; e < edges; e++) FirstUse[e + 1] += FirstUse[e];
            Uses = new (int, TrimData)[FirstUse[edges]];
            var used = new int[edges];
            for (var f = 0; f < faces; f++) foreach (var loop in body.Faces[f].Loops) foreach (var trim in loop)
                if (trim.Edge >= 0) Uses[FirstUse[trim.Edge] + used[trim.Edge]++] = (f, trim);
            Join(tolerance);
        }
        catch (Exception e) { Failure = Reason(e); }
    }

    /// <summary>A rough measure of the work in a face.</summary>
    internal long Size(int face) => 1L * Grids[face].U.Length * Grids[face].V.Length;

    /// <summary>The first problem of the round decides, so that the text does not depend on the threads.</summary>
    internal void Settle() => Failure ??= Problems.FirstOrDefault(p => p is not null);

    private static void Check(CurveData c, int dimension)
    {
        if (c.Dimension != dimension) throw new BadGeometry("a curve has the wrong dimension");
        Spline.Check(c.Degree, c.Count, c.Knots); Check(c.Points, dimension + 1);
    }

    private static void Check(double[] points, int size)
    {
        var sum = 0d; var positive = true;
        for (var i = 0; i < points.Length; i++) { sum += points[i] * 0; if (i % size == size - 1) positive &= points[i] > 0; }
        if (sum != 0 || !positive) throw new BadGeometry("a control point is not a number or has no weight");
    }

    /// <summary>Edges that follow each other in a loop meet. All ends that meet get the place of one of them.</summary>
    private void Join(double tolerance)
    {
        var same = new int[Ends.Length];
        for (var i = 0; i < same.Length; i++) same[i] = i;
        int Root(int i) { while (same[i] != i) i = same[i] = same[same[i]]; return i; }
        foreach (var face in Body.Faces) foreach (var loop in face.Loops)
        {
            int first = -1, last = -1;
            foreach (var trim in loop)
            {
                if (trim.Edge < 0) continue;
                int start = 2 * trim.Edge + (trim.Reversed ? 1 : 0), end = start ^ 1;
                if (first < 0) first = start; else Meet(last, start);
                last = end;
            }
            if (first < 0) throw new BadGeometry("a loop has no edges");
            Meet(last, first);
        }
        void Meet(int a, int b) { a = Root(a); b = Root(b); if (a < b) same[b] = a; else same[a] = b; }

        var curve = new CurveEvaluator();
        for (var e = 0; e < Body.Edges.Length; e++)
        {
            curve.Bind(Body.Edges[e].Curve);
            curve.At(curve.Start, 0); Ends[2 * e] = curve.P;
            curve.At(curve.End, 0); Ends[2 * e + 1] = curve.P;
        }
        for (var i = 0; i < Ends.Length; i++)
        {
            var place = Ends[Root(i)]; // a root is the lowest of its group and stays
            if ((place - Ends[i]).Length <= tolerance) Ends[i] = place; // else the gap is in the model
        }
    }
}
