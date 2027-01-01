using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>
/// Triangles that lie within a tolerance of every face. Neighbouring faces use the same points along their common edge, so no gap
/// opens between them. A sliver of a face less than two tolerances wide may be left out, and its neighbours close over it.
/// The result does not depend on the number of threads.
///
/// Four rounds, each spread over the threads: which edge ends meet in each body, the grid of each face, the points of each
/// edge (fine enough for both its faces), and the triangles of each face.
/// </summary>
public static class BodyMesher
{
    /// <param name="tolerance">The furthest a triangle may lie from the surface it stands for. Looked at in a few places of each
    /// triangle and side, so an odd shape may exceed it by about a tenth.</param>
    /// <param name="options">Threads and cancellation.</param>
    /// <param name="counted">Told the index and triangle count of each finished body, from any thread. What it throws stops the work.</param>
    /// <returns>One result per body, in order. Bad geometry is a <see cref="BodyMesh.Failure"/>, never an exception.</returns>
    public static BodyMesh[] Mesh(IReadOnlyList<BodyData> bodies, double tolerance, ParallelOptions options, Action<int, long>? counted = null)
    {
        if (!(tolerance > 0) || !double.IsFinite(tolerance)) throw new ArgumentOutOfRangeException(nameof(tolerance));
        var crew = new Crew(tolerance, options);
        var work = new BodyWork[bodies.Count];
        crew.Run(bodies.Count, (tools, i) => work[i] = new(bodies[i], tolerance, tools.Effort));

        var faces = Parts(work, w => w.Body.Faces.Length);
        crew.Run(faces.Count, (tools, i) => faces[i].Try(tools, () => { var (w, f) = faces[i]; w.Grids[f] = tools.Grids.Make(w.Body.Faces[f]); }));
        foreach (var w in work) w.Settle();

        var edges = Parts(work, w => w.Body.Edges.Length);
        crew.Run(edges.Count, (tools, i) => edges[i].Try(tools, () => tools.Edges.Sample(edges[i].Body, edges[i].Index)));
        foreach (var w in work) w.Settle();

        faces = Parts(work, w => w.Body.Faces.Length);
        // The largest first, so that no thread is left alone with one at the end.
        faces.Sort((a, b) => b.Body.Size(b.Index).CompareTo(a.Body.Size(a.Index)) is var order && order != 0 ? order : a.Number.CompareTo(b.Number));
        crew.Run(faces.Count, (tools, i) =>
        {
            var (w, f) = faces[i];
            faces[i].Try(tools, () => w.Meshes[f] = tools.Faces.Make(w, f));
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

        internal void Try(Tools tools, Action action)
        {
            if (Body.Effort > Effort.Most) return;
            tools.Effort.Begin(Body);
            try { action(); }
            catch (Exception e) when (BodyWork.IsRefusal(e)) { Body.Problems[Index] = BodyWork.Reason(e); }
            finally { tools.Effort.End(); }
        }
    }

    /// <summary>What one thread reuses from one piece of work to the next.</summary>
    private sealed class Tools
    {
        internal readonly Effort Effort;
        internal readonly FaceGridMaker Grids;
        internal readonly EdgeSampler Edges;
        internal readonly FaceMesher Faces;
        internal Tools(double tolerance, CancellationToken token)
        {
            Effort = new(token); Grids = new(tolerance, Effort); Edges = new(tolerance, Effort); Faces = new(tolerance, Effort);
        }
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
                    if (!_tools.TryTake(out var tools)) tools = new(tolerance, options.CancellationToken);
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

/// <summary>A corner of a face's boundary: in steps of its grid, and in space.</summary>
internal readonly record struct Corner(double X, double Y, Vec Point);

/// <summary>One body and what is known about it so far.</summary>
internal sealed class BodyWork
{
    internal readonly BodyData Body;
    internal int Number, Finished;
    internal string? Failure;
    internal long Effort;
    /// <summary>What went wrong with each face or edge in this round.</summary>
    internal string?[] Problems = [];

    /// <summary>Where each edge starts and ends, two per edge. Ends that meet are in exactly the same place.</summary>
    internal readonly Vec[] Ends = [];
    /// <summary>The trims of edge e are Uses[FirstUse[e]] up to Uses[FirstUse[e + 1]].</summary>
    internal readonly int[] FirstUse = [];
    internal readonly (int Face, TrimData Trim, int Number)[] Uses = [];
    /// <summary>The number of each face's first trim, when all trims of the body are counted.</summary>
    internal readonly int[] FirstTrim = [];
    /// <summary>What each trim of a curved face adds to its boundary, from its start to its end.</summary>
    internal readonly Corner[][] Corners = [];

    internal readonly FaceGrid[] Grids = [];
    /// <summary>The points along each edge.</summary>
    internal readonly Vec[][] Points = [];
    internal readonly FaceMesh[] Meshes = [];

    /// <summary>A body that cannot be done is refused. Cancelling and running out of memory concern the whole drawing.</summary>
    internal static bool IsRefusal(Exception e) => e is not (OperationCanceledException or OutOfMemoryException);
    internal static string Reason(Exception e) => e is BadGeometry ? e.Message : "unexpected: " + e.GetType().Name;

    internal BodyWork(BodyData body, double tolerance, Effort effort)
    {
        Body = body; effort.Begin(this);
        try
        {
            int edges = body.Edges.Length, faces = body.Faces.Length;
            Grids = new FaceGrid[faces]; Meshes = new FaceMesh[faces]; Points = new Vec[edges][];
            FirstUse = new int[edges + 1]; FirstTrim = new int[faces]; Ends = new Vec[2 * edges];
            foreach (var edge in body.Edges) Check(edge.Curve, 3, effort);
            foreach (var face in body.Faces)
            {
                var s = face.Surface;
                Spline.Check(s.DegreeU, s.CountU, s.KnotsU); Spline.Check(s.DegreeV, s.CountV, s.KnotsV);
                if (s.Points.Length != 4 * s.CountU * s.CountV) throw new BadGeometry("a surface has the wrong number of points");
                Check(s.Points, 4, effort);
                if (face.Loops.Length == 0) throw new BadGeometry("a face has no boundary");
                foreach (var loop in face.Loops) foreach (var trim in loop)
                {
                    Check(trim.Curve, 2, effort);
                    if (trim.Edge >= edges) throw new BadGeometry("a trim has no edge");
                    if (trim.Edge >= 0) FirstUse[trim.Edge + 1]++;
                }
            }
            for (var e = 0; e < edges; e++) FirstUse[e + 1] += FirstUse[e];
            Uses = new (int, TrimData, int)[FirstUse[edges]];
            var used = new int[edges]; var number = 0;
            for (var f = 0; f < faces; f++)
            {
                FirstTrim[f] = number;
                foreach (var loop in body.Faces[f].Loops) foreach (var trim in loop)
                {
                    if (trim.Edge >= 0) Uses[FirstUse[trim.Edge] + used[trim.Edge]++] = (f, trim, number);
                    number++;
                }
            }
            Corners = new Corner[number][];
            Join(tolerance, effort); effort.End();
        }
        catch (Exception e) when (IsRefusal(e)) { Failure = Reason(e); }
    }

    /// <summary>A rough measure of the work in a face.</summary>
    internal long Size(int face) => 1L * Grids[face].U.Length * Grids[face].V.Length;

    /// <summary>Too much work goes first, then the first problem of the round, so that the text does not depend on the threads.</summary>
    internal void Settle() => Failure ??= Effort > SurfaceMeshing.Effort.Most ? SurfaceMeshing.Effort.TooMuch : Problems.FirstOrDefault(p => p is not null);

    private static void Check(CurveData c, int dimension, Effort effort)
    {
        if (c.Dimension != dimension) throw new BadGeometry("a curve has the wrong dimension");
        Spline.Check(c.Degree, c.Count, c.Knots); Check(c.Points, dimension + 1, effort);
    }

    private static void Check(double[] points, int size, Effort effort)
    {
        effort.Spend(points.Length / 8);
        double sum = 0, least = double.MaxValue, most = 0;
        // Numbers that are products of several lengths must stay finite too, because nothing else would notice.
        for (var i = 0; i < points.Length; i++) { sum += points[i] * 1e250 * 0; if (i % size == size - 1) { least = Math.Min(least, points[i]); most = Math.Max(most, points[i]); } }
        if (sum != 0 || !(least > 1e-50)) throw new BadGeometry("a control point is not a number, too far away or has no weight");
        if (most > 10 * least) throw new BadGeometry("weights are too different");
    }

    /// <summary>Edges that follow each other in a loop meet. All ends that meet get the place of one of them.</summary>
    private void Join(double tolerance, Effort effort)
    {
        var curve = new CurveEvaluator(effort);
        for (var e = 0; e < Body.Edges.Length; e++)
        {
            curve.Bind(Body.Edges[e].Curve);
            curve.At(curve.Start, 0); Ends[2 * e] = curve.P;
            curve.At(curve.End, 0); Ends[2 * e + 1] = curve.P;
        }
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
        void Meet(int a, int b)
        {
            if (!((Ends[a] - Ends[b]).Length <= tolerance + 2 * (Body.Edges[a / 2].Tolerance + Body.Edges[b / 2].Tolerance))) throw new BadGeometry("a loop does not close");
            a = Root(a); b = Root(b); if (a < b) same[b] = a; else same[a] = b;
        }

        for (var i = 0; i < Ends.Length; i++)
        {
            var place = Ends[Root(i)]; // a root is the lowest of its group and stays
            if ((place - Ends[i]).Length <= tolerance) Ends[i] = place; // else the gap is in the model
        }
    }
}
