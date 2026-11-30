using M2DPlus.Core;
using M2DPlus.Rhino.Sections;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.Geometry;
using Xunit;

namespace M2DPlus.Rhino.Tests;

[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class CrossRevisionSectionVerdictTests(RhinoHost host)
{
    private const double Tol = .001;
    private static Brep Box(double x = 0, double size = 1) => Brep.CreateFromBox(new BoundingBox(new Point3d(x-size, -1, -1), new Point3d(x+size, 1, 1)));
    private static RhinoDoc Model(out Guid first)
    {
        var doc = RhinoDoc.CreateHeadless(null); doc.ModelUnitSystem = UnitSystem.Millimeters; doc.ModelAbsoluteTolerance = Tol;
        using var a = Box(); using var b = Box(5); first = doc.Objects.AddBrep(a); doc.Objects.AddBrep(b); return doc;
    }
    private static void Validate(PreparedScene scene)
    {
        foreach (var source in scene.Prepare(default))
            Assert.Equal("", scene.SectionVerdicts.Verdict(Assert.IsType<SectionCanonical>(source.Canonical), Tol,
                new(Plane.WorldXY, null, .005)));
    }

    [RhinoFact] public void SameIdentityChangedContentInvalidatesExactlyItsOwnVerdicts() => host.Run(() =>
    {
        using var doc = Model(out var changed); using var cache = new SceneCache();
        using var initial = BaselineTests.Capture(doc, cache); Validate(initial.Value);
        Assert.Equal(2, initial.Value.SectionVerdicts.Computations); Assert.Equal(2, cache.CompletedVerdicts.Count);
        using var replacement = Box(size: 1.5); Assert.True(doc.Objects.Replace(changed, replacement));
        using var edited = BaselineTests.Capture(doc, cache); Validate(edited.Value);
        Assert.NotEqual(initial.Value.VisibilityRevision, edited.Value.VisibilityRevision);
        Assert.Equal(1, edited.Value.SectionVerdicts.Computations); Assert.Equal(1, edited.Value.SectionVerdicts.CompletedStoreHits);
        Assert.Equal(3, cache.CompletedVerdicts.Count);
        // Independent route without a cross-revision store has the same completed outcomes.
        using var fresh = WorkerCodec.RestoreScene(WorkerCodec.Capture(edited.Value, default)); Validate(fresh);
        Assert.Equal(2, fresh.SectionVerdicts.Computations);
    });

    [RhinoFact] public void ClearInvalidatesLiveSceneVerdictsAndRejectsTheirLateRefill() => host.Run(() =>
    {
        using var doc = Model(out _); using var cache = new SceneCache();
        using var watch = new DocumentWatch(doc);
        LeaseEntry<PreparedScene>.Lease Capture()
        {
            using var capture = new SceneCapture(doc, watch, null, cache);
            while (!capture.Step(TimeSpan.FromSeconds(30))) { } return capture.Accept();
        }
        using var old = Capture(); Validate(old.Value); cache.Clear();
        Assert.Equal(0, cache.CompletedVerdicts.Count); Assert.False(old.Value.SectionVerdicts.IsDisposed);
        Validate(old.Value); Assert.Equal(4, old.Value.SectionVerdicts.Computations); Assert.Equal(0, cache.CompletedVerdicts.Count);
        using var current = Capture(); Validate(current.Value);
        Assert.Equal(2, current.Value.SectionVerdicts.Computations); Assert.Equal(2, cache.CompletedVerdicts.Count);
        doc.Dispose(); watch.VerifyHostState(); Assert.True(watch.IsClosed); Assert.Equal(0, cache.CompletedVerdicts.Count);
    });

    [RhinoFact] public void ActualDocumentUnitScaleNeverBorrowsAnEarlierUnitNamespace() => host.Run(() =>
    {
        using var doc = Model(out _); using var cache = new SceneCache();
        using var millimetres = BaselineTests.Capture(doc, cache); Validate(millimetres.Value);
        Assert.Equal(1, millimetres.Value.MillimetresPerUnit);
        // Change interpretation only, keeping the numeric source geometry and authored validation planes identical.
        doc.ModelUnitSystem = UnitSystem.Meters;
        using var metres = BaselineTests.Capture(doc, cache); Validate(metres.Value);
        Assert.Equal(1000, metres.Value.MillimetresPerUnit);
        Assert.Equal(2, metres.Value.SectionVerdicts.Computations); Assert.Equal(0, metres.Value.SectionVerdicts.CompletedStoreHits);
        Assert.Equal(4, cache.CompletedVerdicts.Count);
    });

    [RhinoFact] public void LocalDedupDoesNotEscapeTheSceneAndNamespacesNeverCross() => host.Run(() =>
    {
        using var box = Box(); var store = new CompletedSectionVerdicts(); var calls = 0;
        using (var a = new SectionVerdictCache(store, "doc-a/units-mm/policy-1"))
        using (var b = new SectionVerdictCache(store, "doc-a/units-mm/policy-1"))
        {
            string Local() { calls++; return ""; }
            Assert.Equal("", a.LocalVerdict(box, Tol, Local)); Assert.Equal("", a.LocalVerdict(box, Tol, Local));
            Assert.Equal("", b.LocalVerdict(box, Tol, Local)); Assert.Equal(2, calls); Assert.Equal(0, store.Count);
        }
        var shape = new SectionCanonical("stable/" + GeometryFingerprint.Compute(box), 1, box.DuplicateBrep);
        foreach (var ns in new[] { "doc-a/mm/policy-1", "doc-b/mm/policy-1", "doc-a/m/policy-1", "doc-a/mm/policy-2" })
        {
            using var verdicts = new SectionVerdictCache(store, ns); Assert.Equal("", verdicts.Verdict(shape, Tol));
            Assert.Equal(1, verdicts.Computations);
        }
        Assert.Equal(4, store.Count);
    });

    [RhinoFact] public void ExactScaleToleranceAndLocalNearFarSlabsKeyCanonicalResults() => host.Run(() =>
    {
        using var box = Box(); var store = new CompletedSectionVerdicts();
        var shape = new SectionCanonical("doc/stable/" + GeometryFingerprint.Compute(box), 1, box.DuplicateBrep);
        var slab = new SectionValidation(Plane.WorldXY, null, .005);
        void Read(SectionCanonical canonical, double tolerance, SectionValidation validation, bool hit = false)
        {
            using var verdicts = new SectionVerdictCache(store, "mm/fingerprint/policy");
            Assert.Equal("", verdicts.Verdict(canonical, tolerance, validation));
            Assert.Equal(hit ? 0 : 1, verdicts.Computations); Assert.Equal(hit ? 1 : 0, verdicts.CompletedStoreHits);
        }
        Read(shape, Tol, slab); Read(shape, Tol, slab, hit: true);
        Read(shape, Tol * 2, slab); Read(shape, Tol, slab with { Margin = .006 });
        Read(shape, Tol, slab with { Near = new Plane(new Point3d(0, 0, .25), Vector3d.ZAxis) });
        Read(shape, Tol, slab with { Far = new Plane(new Point3d(0, 0, -.5), -Vector3d.ZAxis) });
        Read(shape with { Scale = 2 }, Tol, slab);
        Read(shape with { Placement = Transform.Translation(0, 0, .5) }, Tol, slab);
        Read(shape with { Placement = Transform.Mirror(Plane.WorldYZ) }, Tol, slab);
        Assert.Equal(8, store.Count);
    });

    [RhinoTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void RefusalsReuseOnlyTheirExplicitOriginClassification(bool reusable) => host.Run(() =>
    {
        var store = new CompletedSectionVerdicts(); var calls = 0;
        GeometryBase Copy() { calls++; throw new SectionFailure("same refusal text", reusable); }
        for (var i = 0; i < 2; i++)
        {
            using var scope = new ReuseScope(); using var verdicts = new SectionVerdictCache(store, "doc/unit/policy");
            Assert.Equal("same refusal text", verdicts.Verdict(new("content-sha/stable", 1, Copy), Tol));
            Assert.Equal(reusable, scope.Reusable);
        }
        Assert.Equal(reusable ? 1 : 2, calls); Assert.Equal(reusable ? 1 : 0, store.Count);
    });

    [RhinoFact] public void GateCancellationOomAndThrownNativeFailuresNeverBecomeCompletedEntries() => host.Run(() =>
    {
        foreach (var error in new Exception[] { new SectionIntersectionGateException("injected gate failure"),
            new OperationCanceledException(), new OutOfMemoryException(), new InvalidOperationException("native failure") })
        {
            var store = new CompletedSectionVerdicts(); var calls = 0;
            GeometryBase Copy() { calls++; throw error; }
            for (var i = 0; i < 2; i++)
            {
                using var verdicts = new SectionVerdictCache(store, "doc/unit/policy");
                Assert.Same(error, Assert.ThrowsAny<Exception>(() => verdicts.Verdict(new("content-sha/stable", 1, Copy), Tol)));
                Assert.Equal(0, store.Count);
            }
            Assert.Equal(2, calls);
        }
    });

    private static ViewRequest View()
    {
        var view = ViewRequest.Parse(new Box(Plane.WorldXY, new Interval(-10, 10), new Interval(-10, 10), new Interval(-5, 0)));
        var settings = Settings.Resolve([new("v", "cut", view.Kind, true, 5, Tol, 5)], [["hidden=on", "tolerance=0.001"]], DocumentUnits.Millimetres);
        Assert.False(settings.HasErrors); return view with { Settings = settings.Views[0] };
    }
    private static DrawingWorkerPool Pool() => new(new WorkerOptions
    {
        Count = 1, HldWorkerLimit = 1, TestFault = "verdict-cache",
        Directory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/M2DPlus.Worker/bin",
            new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net" + Environment.Version.Major + ".0-windows"))
    });
    [RhinoFact] public void QueuedCurrentRequestAcrossClearCompletesOnFreshWorkers() => host.Run(() =>
    {
        using var doc = Model(out _); using var scenes = new SceneCache(); using var pool = Pool(); var view = View();
        using var scene = BaselineTests.Capture(doc, scenes);
        Task<DrawingBatch> Solve(int generation) => pool.SolveAsync(scene.Value, new(scene.Value.Revision, "v", "s", generation),
            [view], new() { MultipleThreads = false }, default);
        using (var seed = Solve(1).GetAwaiter().GetResult()) Assert.True(seed.Complete);
        var oldPid = Assert.Single(pool.ProcessIds);
        var batch = (SemaphoreSlim)typeof(DrawingWorkerPool).GetField("_batch", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(pool)!;
        batch.Wait();
        Task<DrawingBatch> pending; Task clear;
        try { pending = Solve(2); Assert.False(pending.IsCompleted); clear = pool.ClearAsync(); }
        finally { batch.Release(); }
        using var result = pending.GetAwaiter().GetResult(); clear.GetAwaiter().GetResult();
        Assert.True(result.Complete); Assert.Null(Assert.Single(result.Views).Error);
        Assert.NotEqual(oldPid, Assert.Single(pool.ProcessIds));
        Assert.Contains("TEST completed verdicts: retained=2; hits=0; computations=2", result.Views[0].Diagnostics);
    });
    [RhinoFact] public void ClosingOneDocumentPreservesOtherScenesGeometryAndCompletedVerdicts() => host.Run(() =>
    {
        using var a = Model(out _); using var b = Model(out _); using var cache = new SceneCache();
        using var watchA = new DocumentWatch(a);
        using var sceneA = BaselineTests.Capture(a, cache); using var sceneB = BaselineTests.Capture(b, cache);
        Validate(sceneA.Value); Validate(sceneB.Value); Assert.Equal(4, cache.CompletedVerdicts.Count);
        var retained = cache.RetainedBytes;
        using (var unrelated = RhinoDoc.CreateHeadless(null))
        {
            using var watch = new DocumentWatch(unrelated); unrelated.Dispose(); watch.VerifyHostState();
            Assert.Equal(4, cache.CompletedVerdicts.Count); Assert.Equal(retained, cache.RetainedBytes);
        }
        a.Dispose(); watchA.VerifyHostState();
        Assert.Equal(2, cache.CompletedVerdicts.Count); Assert.Equal(retained, cache.RetainedBytes);
        using var againB = BaselineTests.Capture(b, cache); Assert.Same(sceneB.Value, againB.Value);
        Validate(againB.Value); Assert.Equal(2, againB.Value.SectionVerdicts.Computations);
        Validate(sceneA.Value); Assert.Equal(2, cache.CompletedVerdicts.Count); // A leased closed scene cannot refill.
    });
    [RhinoFact] public void ClosingOneDocumentForgetsWorkerVerdictsWithoutRestartingOrLosingSiblingHits() => host.Run(() =>
    {
        using var a = Model(out _); using var b = Model(out _); using var cache = new SceneCache(); using var pool = Pool();
        using var watchA = new DocumentWatch(a); var view = View(); var serialA = a.RuntimeSerialNumber;
        using var sceneA = BaselineTests.Capture(a, cache); using var sceneB = BaselineTests.Capture(b, cache);
        DrawingBatch Solve(PreparedScene scene, int generation) => pool.SolveAsync(scene, new(scene.Revision, "v", "s", generation),
            [view], new() { MultipleThreads = false }, default).GetAwaiter().GetResult();
        using (var first = Solve(sceneA.Value, 1)) Assert.True(first.Complete);
        var pid = Assert.Single(pool.ProcessIds);
        using (var second = Solve(sceneB.Value, 2)) Assert.Contains("TEST completed verdicts: retained=4; hits=0; computations=2", second.Views[0].Diagnostics);
        a.Dispose(); watchA.VerifyHostState();
        // Idempotent await also acts as a barrier for the central handler's asynchronous notification.
        pool.ForgetDocumentAsync(serialA).GetAwaiter().GetResult();
        Assert.Equal(pid, Assert.Single(pool.ProcessIds));
        using var remaining = Solve(sceneB.Value, 3);
        Assert.Contains("TEST completed verdicts: retained=2; hits=2; computations=2", remaining.Views[0].Diagnostics);
        Assert.Equal(pid, Assert.Single(pool.ProcessIds));
    });
    private static void Equal(ViewDrawing expected, ViewDrawing actual)
    {
        HldFixtureComparison.Equal(expected, actual);
        var a = WorkerCodec.Decode<WorkerCodec.Drawing>(WorkerCodec.CaptureDrawing(expected, true));
        var b = WorkerCodec.Decode<WorkerCodec.Drawing>(WorkerCodec.CaptureDrawing(actual, true));
        Assert.Equal(WorkerCodec.Encode(new { a.Pieces, a.Regions, a.OverlapOnlyRegions }), WorkerCodec.Encode(new { b.Pieces, b.Regions, b.OverlapOnlyRegions }));
        Assert.Equal(WorkerCodec.Encode(expected.Report), WorkerCodec.Encode(actual.Report));
        // Execution counters/timings truthfully change when validation is skipped. All domain/refusal messages match.
        static IEnumerable<string> Domain(ViewDrawing v) => v.Diagnostics.Where(d => !new[]
            { "TEST ", "Worker:", "Section work:", "Compute:", "Admission:", "In-process", "Route:" }.Any(p => d.StartsWith(p, StringComparison.Ordinal)));
        Assert.Equal(Domain(expected), Domain(actual));
    }
    [RhinoFact] public void WorkerSceneReplacementClearRestartAndHostRouteKeepIdenticalSingleThreadResults() => host.Run(() =>
    {
        using var doc = Model(out var changed); using var scenes = new SceneCache(); using var pool = Pool(); var view = View();
        DrawingBatch Worker(PreparedScene scene, int generation) => pool.SolveAsync(scene, new(scene.Revision, "v", "s", generation), [view],
            new() { MultipleThreads = false }, default).GetAwaiter().GetResult();
        using var initial = BaselineTests.Capture(doc, scenes);
        using (var seed = Worker(initial.Value, 1)) Assert.Contains("TEST completed verdicts: retained=2; hits=0; computations=2", seed.Views[0].Diagnostics);
        var seedPid = Assert.Single(pool.ProcessIds);
        using var replacement = Box(size: 1.5); Assert.True(doc.Objects.Replace(changed, replacement));
        using var edited = BaselineTests.Capture(doc, scenes);
        using var reused = Worker(edited.Value, 2); Assert.Equal(seedPid, Assert.Single(pool.ProcessIds));
        Assert.Contains("TEST completed verdicts: retained=3; hits=1; computations=1", reused.Views[0].Diagnostics);
        Assert.False(reused.Views[0].MultipleThreads);
        pool.ClearAsync().GetAwaiter().GetResult(); Assert.Empty(pool.ProcessIds);
        using var cold = Worker(edited.Value, 3); Assert.NotEqual(seedPid, Assert.Single(pool.ProcessIds));
        Assert.Contains("TEST completed verdicts: retained=2; hits=0; computations=2", cold.Views[0].Diagnostics);
        Equal(cold.Views[0], reused.Views[0]);
        using var hostResult = NativeDrawing.SolveBorrowedAsync(edited.Value, new(edited.Value.Revision, "v", "s", 4), [view],
            new() { MultipleThreads = false }, default, null).GetAwaiter().GetResult();
        Equal(hostResult.Views[0], reused.Views[0]);
    });
}
