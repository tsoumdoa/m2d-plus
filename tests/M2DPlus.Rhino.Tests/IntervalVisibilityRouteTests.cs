using M2DPlus.Core;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Rhino.Experimental.IntervalVisibility;
using M2DPlus.Rhino.Services;
using Rhino.Geometry;
using Xunit;
using static M2DPlus.Rhino.Tests.IntervalVisibilityRhinoTests;

namespace M2DPlus.Rhino.Tests;

/// <summary>Where M2D+ draws on Windows: in Rhino's own process when the job fits, else where HLD's estimate sends it.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class IntervalVisibilityRouteTests(RhinoHost host)
{
    private const string Inside = "host process", Worker = "isolated worker";
    // HLD would not be allowed in Rhino's process, as with any model of some size.
    private static NativeSettings Heavy() => new() { Scheduler = new(1) };
    private static readonly MachineMemory OrdinaryPc = new(16 * WorkerMemoryPolicy.GiB, 8 * WorkerMemoryPolicy.GiB), LittleFree = OrdinaryPc with { AvailableBytes = 700L << 20 };
    private static DrawingWorkerPool Pool() => new(new() { Count = 1, Directory = WorkerDirectory });
    private static DrawingBatch Draw(PreparedScene scene, DrawingWorkerPool pool, ViewRequest[] views, NativeSettings? settings = null, Func<MachineMemory>? memory = null, ViewRequest[]? request = null, IProgress<JobProgress>? progress = null) =>
        DrawingExecution.SolveBorrowedAsync(scene, new(scene.Revision, "route", "route", 1), views, settings ?? Heavy(), default, progress, pool, request, memory ?? (() => OrdinaryPc)).GetAwaiter().GetResult();
    private sealed class Reports : List<JobProgress>, IProgress<JobProgress> { public void Report(JobProgress value) { lock (this) Add(value); } }
    private static Box Slab(double top) => new(Plane.WorldXY, new Interval(-1, 11), new Interval(-1, 11), new Interval(1, top));

    [RhinoFact] public void ADrawingThatFitsIsMadeInRhinosProcessWithTheWorkersLines() => host.Run(() =>
    {
        using var doc = Document(); using var box = Cube(); using var ball = new Sphere(new Point3d(5, 5, 12), 4).ToBrep();
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(box, [], "box"), new(ball, [], "ball")]);
        using var pool = Pool(); var calls = NativeDrawing.HldCalls;
        ViewRequest[] views = [View(scene.Value, "SW"), View(scene.Value, "Top"), View(scene.Value, Slab(5)), View(scene.Value, Slab(7))];
        var progress = new Reports(); using var inside = Draw(scene.Value, pool, views, progress: progress); using var cut = Draw(scene.Value, pool, [View(scene.Value, Slab(5), extra: "cutonly=on")]);
        Assert.Empty(pool.ProcessIds); Assert.Equal(calls, NativeDrawing.HldCalls);
        Assert.All(inside.Views.Concat(cut.Views), v =>
        {
            Assert.Null(v.Error); Assert.Equal(Inside, v.Realization); Assert.DoesNotContain("worker", v.Info, StringComparison.Ordinal);
            Assert.StartsWith("Route: in Rhino's process", Assert.Single(v.Diagnostics, d => d.StartsWith("Route:", StringComparison.Ordinal)));
        });
        Assert.All(progress, p => Assert.Equal(0, p.Workers)); Assert.Equal([0, 1, 2, 3], progress.Where(p => p.Phase == JobPhase.Drawing).Select(p => p.Done).Distinct());
        Assert.Equal([ViewSteps.Meshing, ViewSteps.Lines, ViewSteps.Output], progress.Where(p => p is { Phase: JobPhase.Drawing, Done: 0, Step: not null }).Select(p => p.Step));
        using var worker = pool.SolveAsync(scene.Value, new(scene.Value.Revision, "route", "route", 2), views, new(), default).GetAwaiter().GetResult();
        for (var i = 0; i < views.Length; i++)
        { Assert.True(inside.Views[i].IntervalRan, inside.Views[i].Info); Assert.Equal(Lines(worker.Views[i]), Lines(inside.Views[i])); Assert.Equal(worker.Views[i].Regions.Count, inside.Views[i].Regions.Count); }
    });

    [RhinoFact] public void OtherEnginesKeepTheirRoute() => host.Run(() =>
    {
        using var doc = Document(); using var body = Cube();
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "body")]);
        using var pool = Pool(); ViewRequest ours = View(scene.Value, "SW"), hld = View(scene.Value, "Top", "hld");
        foreach (var views in new ViewRequest[][] { [hld], [View(scene.Value, "SW", "raster")], [ours, hld] })
        {
            using var batch = Draw(scene.Value, pool, views);
            Assert.All(batch.Views, v => { Assert.Null(v.Error); Assert.Equal(Worker, v.Realization); Assert.DoesNotContain("Route:", v.Info); });
        }
        // The whole request decides, not what is left to draw: the workers hold what the last drawing kept.
        using var one = Draw(scene.Value, pool, [ours], request: [ours, hld]); Assert.Equal(Worker, one.Views[0].Realization);
        using var light = Draw(scene.Value, pool, [hld], new()); Assert.Equal(Inside, light.Views[0].Realization); Assert.DoesNotContain("Route:", light.Views[0].Info);
    });

    [RhinoFact] public void WithoutWorkersAFailureTakesTheMacRoute() => host.Run(() =>
    {
        using var doc = Document(); using var body = Cube();
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "body")]);
        using var pool = Pool(); ViewRequest[] sections = [View(scene.Value, Slab(5)), View(scene.Value, Slab(7))];
        var original = HostPlatform.OverrideForTests; HostPlatform.OverrideForTests = HostOs.MacOS;
        try
        {
            var started = 0; using var next = Draw(scene.Value, pool, sections, new()
            { Scheduler = new(2 * WorkerMemoryPolicy.GiB), MeshEngineStarting = () => { if (++started == 1) throw new InvalidOperationException("injected ordinary failure"); } });
            Assert.All(next.Views, v => { Assert.Null(v.Error); Assert.True(v.IntervalRan, v.Info); Assert.Contains("Route: handed on", v.Info); Assert.Contains("Route: in Rhino's process (macOS", v.Info); });
        }
        finally { HostPlatform.OverrideForTests = original; }
        Assert.Empty(pool.ProcessIds);
    });

    [RhinoFact] public void TooLittleMemoryHandsTheJobOnAndTheNextTryIsRefusedAtOnce() => host.Run(() =>
    {
        using var doc = Document(); using var ball = new Sphere(Point3d.Origin, 10_000).ToBrep(); // more triangles than fit
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(ball, [], "ball")]);
        using var pool = Pool(); var view = View(scene.Value, "Top"); var calls = NativeDrawing.HldCalls;
        // Enough when it is asked for, little once the slot is held.
        var readings = 0; using var batch = Draw(scene.Value, pool, [view], memory: () => ++readings == 1 ? OrdinaryPc : LittleFree); var drawing = batch.Views[0];
        Assert.Equal(2, readings); Assert.Null(drawing.Error); Assert.True(drawing.IntervalRan, drawing.Info); Assert.Equal(Worker, drawing.Realization);
        var reason = Assert.Single(drawing.Diagnostics, d => d.StartsWith("Route:", StringComparison.Ordinal));
        Assert.StartsWith("Route: handed on after a try in Rhino's process: ", reason); Assert.Contains("tessellation exceeds", reason); Assert.Equal(calls, NativeDrawing.HldCalls);
        var store = scene.Value.KeptDrawings!; Assert.Equal(0, store.Bytes);
        var key = new ShapeReader.Key(Assert.Single(scene.Value.TransportLeaves).Key, Affine.Identity, IntervalPolicy.MeshTolerance(drawing.Tolerance, 1), scene.Value.AngleTolerance); Assert.True(store.Triangles([key]) > 500_000, store.Triangles([key]).ToString());
        // The drawings of a set stay in memory, and for the next one there may be too little left.
        readings = 0; using var set = Draw(scene.Value, pool, [view, View(scene.Value, "SW")], memory: () => ++readings < 3 ? OrdinaryPc : OrdinaryPc with { AvailableBytes = 200L << 20 });
        Assert.Equal(3, readings); Assert.All(set.Views, v => { Assert.Null(v.Error); Assert.Equal(Worker, v.Realization); Assert.Contains("Route: handed on", v.Info); });
    });

    [RhinoFact] public void AFailureHandsTheJobOnButACriticalOneEscapes() => host.Run(() =>
    {
        using var doc = Document(); using var body = Cube();
        using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache, [new(body, [], "body")]);
        using var pool = Pool(); var calls = NativeDrawing.HldCalls;
        foreach (var source in new object[] { "SW", Slab(5) })
        {
            ViewRequest[] views = [View(scene.Value, "Top"), View(scene.Value, source)]; var started = 0;
            using var batch = Draw(scene.Value, pool, views, Heavy() with { MeshEngineStarting = () => { if (++started == 2) throw new InvalidOperationException("injected ordinary failure"); } });
            Assert.Equal(2, started); // one view was drawn when the other failed
            Assert.All(batch.Views, v =>
            {
                Assert.Null(v.Error); Assert.True(v.IntervalRan, v.Info); Assert.Equal(Worker, v.Realization);
                Assert.Equal("Route: handed on after a try in Rhino's process: injected ordinary failure", Assert.Single(v.Diagnostics, d => d.StartsWith("Route:", StringComparison.Ordinal)));
            });
            foreach (var error in new Exception[] { new OutOfMemoryException("injected"), new AccessViolationException("injected") })
            {
                var settings = Heavy() with { MeshEngineStarting = () => throw error };
                Assert.Same(error, Assert.ThrowsAny<Exception>(() => Draw(scene.Value, pool, views, settings))); Assert.False(settings.Scheduler.Busy);
            }
        }
        Assert.Equal(calls, NativeDrawing.HldCalls);
    });

    [RhinoFact] public void CancellingHalfWayFreesTheSlotAndEveryLease() => host.Run(() =>
    {
        using var doc = Document(); using var body = Cube(); CaptureInput[] inputs = [new(body, [], "body")];
        using var scenes = new SceneCache(); using var pool = Pool(); using var cache = new DrawingCache { Workers = pool }; var calls = NativeDrawing.HldCalls;
        var lease = BaselineTests.Capture(doc, scenes, inputs); var scene = lease.Value;
        ViewRequest[] views = [View(scene, "SW"), View(scene, "Top"), View(scene, "Front")]; Plane[] targets = [Plane.WorldXY, Plane.WorldXY, Plane.WorldXY];
        using var cancel = new CancellationTokenSource(); var started = 0; var settings = Heavy();
        DrawingBatch Solve(LeaseEntry<PreparedScene>.Lease owned, NativeSettings with, CancellationToken token) =>
            cache.SolveAsync(owned, new(scene.Revision, "route", "route", 1), views, with, targets, token).GetAwaiter().GetResult();
        Assert.ThrowsAny<OperationCanceledException>(() => Solve(lease, settings with { MeshEngineStarting = () => { if (++started == 2) cancel.Cancel(); } }, cancel.Token));
        Assert.Equal(2, started); Assert.False(settings.Scheduler.Busy); Assert.Empty(pool.ProcessIds);
        using (var next = Solve(BaselineTests.Capture(doc, scenes, inputs), settings, default)) Assert.All(next.Views, v => { Assert.True(v.IntervalRan, v.Info); Assert.Equal(Inside, v.Realization); });
        Assert.Equal(calls, NativeDrawing.HldCalls); scenes.Clear(); Assert.True(scene.SectionVerdicts.IsDisposed); // no lease keeps the scene
    });

    [RhinoFact] public void TheNextDrawingReusesTheGeometryOfWhatStayed() => host.Run(() =>
    {
        using var doc = Document(.1); using var cache = new SceneCache(); using var box = Cube(); using var ball = new Sphere(new Point3d(5, 5, 12), 3).ToBrep();
        using var far = new Box(Plane.WorldXY, new Interval(30, 40), new Interval(0, 10), new Interval(0, 10)).ToBrep();
        using var pool = Pool(); using var first = BaselineTests.Capture(doc, cache, [new(box, [], "box"), new(ball, [], "ball"), new(far, [], "far")]);
        using var before = Draw(first.Value, pool, [View(first.Value, "Top"), View(first.Value, "SW")]); var store = first.Value.KeptDrawings!; Assert.All(before.Views, v => Assert.Contains("changed=3;", v.Info));
        using var moved = ball.DuplicateBrep(); moved.Translate(3, 0, 0); using var second = BaselineTests.Capture(doc, cache, [new(box, [], "box"), new(moved, [], "ball"), new(far, [], "far")]);
        using var after = Draw(second.Value, pool, [View(second.Value, "Top"), View(second.Value, "no such view")]); Assert.Same(store, second.Value.KeptDrawings); Assert.Contains("changed=2;", after.Views[0].Info); // one is gone, one is new
        Assert.Contains("no such view", after.Views[1].Error); Assert.Empty(after.Views[1].Items); // and it takes nothing from the others
        store.Clear(); using var fresh = Draw(second.Value, pool, [View(second.Value, "Top")]); Assert.Contains("changed=3;", fresh.Views[0].Info); IntervalDrawingTests.Same(fresh.Views[0], after.Views[0], 1e-9);
        Assert.NotEqual(Lines(before.Views[0]), Lines(after.Views[0])); Assert.Empty(pool.ProcessIds);
    });
}
