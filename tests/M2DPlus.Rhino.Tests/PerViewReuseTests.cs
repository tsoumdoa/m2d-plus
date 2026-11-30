using M2DPlus.Core;
using M2DPlus.Core.Sections;
using M2DPlus.Rhino.Sections;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.Geometry;
using Xunit;

namespace M2DPlus.Rhino.Tests;

[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class PerViewReuseTests(RhinoHost host)
{
    [RhinoFact] public void LatestLargeSetAndMoreThan32ViewsNeverRerunHldForPresentation() => host.Run(() =>
    {
        using var doc = Model(); using var scenes = new SceneCache(); using var scene = BaselineTests.Capture(doc, scenes);
        // A tiny target exercises both individual oversize views and an oversize whole set without allocating 512 MiB.
        var budget = new CompletedSetBudget<ViewDrawing>(1);
        using var pool = Pool(); using var cache = new DrawingCache(budget) { Workers = pool };
        var views = Enumerable.Range(0, 34).Select(i => Resolve("Top") with { Name = "view " + i }).ToArray();
        using var seed = Draw(cache, scene, views); var calls = NativeDrawing.HldCalls;
        Assert.True(budget.RetainedBytes > budget.LimitBytes); Assert.Equal(34, cache.LastMissCount);
        budget.EvictAll();
        var styled = views.Select(v => Resolve("Top", "scale=1:50", "hidden=on", "beyond=off") with { Name = v.Name }).ToArray();
        using var output = cache.SolveAsync(scene.Share(), new(scene.Value.Revision, "views", "style", 2), styled,
            new() { MultipleThreads = false }, [new Plane(new Point3d(20, 30, 0), Vector3d.ZAxis)], default).GetAwaiter().GetResult();
        Assert.Equal(calls, NativeDrawing.HldCalls); Assert.Equal(0, cache.LastMissCount);
        Assert.All(output.Views, v => { Assert.True(v.Reused); Assert.Equal(50, v.Settings!.Scale); });
        cache.Clear(); Assert.Equal(0, budget.RetainedBytes);
        using var independent = output.Views[0].Items[0].CopyGeometry(); Assert.True(independent.IsValid);
    });

    [RhinoFact] public void CompletedGeometryVerificationRefusalsAreReusableButMissingNativeResultsAreNot() => host.Run(() =>
    {
        using var surface = new PlaneSurface(Plane.WorldXY, new Interval(0, 2), new Interval(0, 3));
        using var open = surface.ToBrep();
        using (var scope = new ReuseScope())
        {
            // A solid trim returning an open shell fails completed geometry verification.
            Assert.True(Assert.Throws<SectionFailure>(() => PhysicalSectionClipper.VerifyRetained([open], true)).Reusable);
            // Completed regions whose area disagrees with the authored loops are refused.
            Assert.True(Assert.Throws<SectionFailure>(() => SectionGeometry.CompletePlanarRegions([open.DuplicateBrep()], 100, .001)).Reusable);
            Assert.True(scope.Reusable);
        }
        using (var scope = new ReuseScope())
        {
            Assert.False(Assert.Throws<SectionFailure>(() => SectionGeometry.CompletePlanarRegions(null, 100, .001)).Reusable);
            Assert.False(scope.Reusable);
        }
        using (var scope = new ReuseScope())
        {
            Assert.False(Assert.Throws<SectionFailure>(() => PhysicalSectionClipper.VerifyRetained([], true)).Reusable);
            Assert.False(scope.Reusable);
        }
    });

    private static DrawingWorkerPool Pool(bool installed = false) => new(new()
    {
        Count = 1,
        Directory = installed ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/M2DPlus.Worker/bin", new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net" + Environment.Version.Major + ".0-windows")) : Path.Combine(Path.GetTempPath(), "m2d-absent-reuse-worker"),
        ReadMemory = () => new(64 * WorkerMemoryPolicy.GiB, 48 * WorkerMemoryPolicy.GiB)
    });
    private static RhinoDoc Model()
    {
        var doc = RhinoDoc.CreateHeadless(null); doc.ModelUnitSystem = UnitSystem.Millimeters; doc.ModelAbsoluteTolerance = .001;
        using var box = Brep.CreateFromBox(new BoundingBox(new Point3d(-2, -3, -4), new Point3d(2, 3, 4)));
        doc.Objects.AddBrep(box); doc.Objects.AddLine(new Point3d(-5, 1, 1), new Point3d(6, 1, 1));
        return doc;
    }
    private static ViewRequest Resolve(object source, params string[] settings)
    {
        var view = ViewRequest.Parse(source);
        var resolved = Settings.Resolve([new("v", view.Name, view.Kind, view.Cut is not null, 50, .001, view.Cut?.SourceDepth)],
            [settings.Length == 0 ? ["hidden=on", "beyond=off"] : settings], DocumentUnits.Millimetres);
        Assert.False(resolved.HasErrors);
        return view with { Settings = resolved.Views[0] };
    }
    private static ViewRequest Box(double x = 0) => Resolve(new Box(new Plane(new Point3d(x, 0, 0), Vector3d.ZAxis), new Interval(-10, 10), new Interval(-10, 10), new Interval(-10, 0)));
    private static DrawingBatch Draw(DrawingCache cache, LeaseEntry<PreparedScene>.Lease scene, ViewRequest[] views, long generation = 1,
        NativeSettings? settings = null, CancellationToken token = default) => cache.SolveAsync(scene.Share(),
            new(scene.Value.Revision, "views", "settings", generation), views, settings ?? new() { MultipleThreads = false }, [], token).GetAwaiter().GetResult();
    private static void Equal(DrawingBatch fresh, DrawingBatch reused, bool archives = true)
    {
        Assert.True(reused.Complete); Assert.Equal(fresh.Views.Count, reused.Views.Count);
        for (var i = 0; i < fresh.Views.Count; i++)
        {
            var a = fresh.Views[i]; var b = reused.Views[i];
            HldFixtureComparison.Equal(a, b); Assert.Equal(a.Frame, b.Frame);
            Assert.Equal(WorkerCodec.Encode(a.Report), WorkerCodec.Encode(b.Report));
            Assert.Equal(a.Regions.Select(r => (r.Region.Status, r.Region.Area, r.Region.Uncertainty)), b.Regions.Select(r => (r.Region.Status, r.Region.Area, r.Region.Uncertainty)));
            if (!archives) continue;
            var left = WorkerCodec.Decode<WorkerCodec.Drawing>(WorkerCodec.CaptureDrawing(a));
            var right = WorkerCodec.Decode<WorkerCodec.Drawing>(WorkerCodec.CaptureDrawing(b));
            Assert.Equal(WorkerCodec.Encode(left.Pieces), WorkerCodec.Encode(right.Pieces));
            Assert.Equal(WorkerCodec.Encode(left.Regions), WorkerCodec.Encode(right.Regions));
        }
    }

    [RhinoFact] public void MoveOneViewChangeSettingsDuplicateAndGeometryEditMatchFreshSingleThread() => host.Run(() =>
    {
        using var doc = Model(); using var scenes = new SceneCache(); using var scene = BaselineTests.Capture(doc, scenes);
        using var pool = Pool(); using var cache = new DrawingCache { Workers = pool };
        ViewRequest[] views = [Box(), Resolve("Top"), Resolve("Front")];
        using var seed = Draw(cache, scene, views); Assert.Equal(3, cache.LastMissCount);
        views[0] = Box(.25);
        using var moved = Draw(cache, scene, views, 2); Assert.Equal(1, cache.LastMissCount);
        Assert.False(moved.Views[0].Reused); Assert.True(moved.Views[1].Reused); Assert.True(moved.Views[2].Reused);
        Assert.DoesNotContain(moved.Views[1].Phases.Seconds.Keys, p => p == "native solve");
        Assert.DoesNotContain(moved.Views[1].Diagnostics, p => p.StartsWith("Admission:"));
        using (var freshCache = new DrawingCache { Workers = pool })
        using (var fresh = Draw(freshCache, scene, views)) Equal(fresh, moved);
        views[1] = Resolve("Top", "hidden=off", "beyond=off");
        using var toggled = Draw(cache, scene, views, 3); Assert.Equal(1, cache.LastMissCount);
        using (var freshCache = new DrawingCache { Workers = pool })
        using (var fresh = Draw(freshCache, scene, views)) Equal(fresh, toggled);
        ViewRequest[] duplicated = [views[2], views[0], views[2], views[1]];
        using var duplicate = Draw(cache, scene, duplicated, 4); Assert.Equal(0, cache.LastMissCount);
        Assert.All(duplicate.Views, v => Assert.True(v.Reused));
        using (var freshCache = new DrawingCache { Workers = pool })
        using (var fresh = Draw(freshCache, scene, duplicated)) Equal(fresh, duplicate);
        doc.Objects.AddLine(new Point3d(20, 0, 0), new Point3d(21, 0, 0));
        using var edited = BaselineTests.Capture(doc, scenes);
        Assert.NotEqual(scene.Value.VisibilityRevision, edited.Value.VisibilityRevision);
        using var afterEdit = Draw(cache, edited, views, 5); Assert.Equal(3, cache.LastMissCount);
        using (var freshCache = new DrawingCache { Workers = pool })
        using (var fresh = Draw(freshCache, edited, views)) Equal(fresh, afterEdit);
        cache.Clear(); using var geometry = duplicate.Views[0].Items[0].CopyGeometry(); Assert.True(geometry.IsValid);
    });

    [RhinoFact] public void StylePatternRepairInvalidatesCutsEvenWhenVisibilityRevisionStaysTheSame() => host.Run(() =>
    {
        using var doc = Model(); using var scenes = new SceneCache(); using var original = BaselineTests.Capture(doc, scenes);
        LeaseEntry<PreparedScene> Styled(bool invalid)
        {
            var style = SectionStyleSnapshot.Default() with { HasStyle = true, Pattern = invalid ? new("invalid empty pattern", false, []) : new("solid", true, []) };
            return new(new PreparedScene("style-" + invalid, original.Value.TransportLeaves.Select(l => l with
            { Geometry = l.Geometry.Share(), Section = l.Section with { Style = style } }).ToList(), new(), .001));
        }
        using var badOwner = Styled(true); using var bad = badOwner.Acquire();
        using var goodOwner = Styled(false); using var good = goodOwner.Acquire();
        Assert.Equal(bad.Value.VisibilityRevision, good.Value.VisibilityRevision);
        using var pool = Pool(); using var cache = new DrawingCache { Workers = pool };
        ViewRequest[] views = [Box(), Resolve("Top")];
        using var refused = Draw(cache, bad, views); Assert.Empty(refused.Views[0].Regions);
        Assert.Equal(DrawingReuse.Reusable, refused.Views[0].Reuse);
        using var repaired = Draw(cache, good, views, 2); Assert.Equal(1, cache.LastMissCount);
        Assert.NotEmpty(repaired.Views[0].Regions); Assert.True(repaired.Views[1].Reused);
        using var freshCache = new DrawingCache { Workers = pool }; using var fresh = Draw(freshCache, good, views);
        Equal(fresh, repaired);
    });

    [RhinoFact] public void SourceAndSectionerValidPatternChangesReuseButAdmissionRepairsMiss() => host.Run(() =>
    {
        using var doc = Model(); using var scenes = new SceneCache(); using var original = BaselineTests.Capture(doc, scenes);
        var a = SectionStyleSnapshot.Default() with { HasStyle = true, Pattern = new("A", true, []) };
        var b = a with { Pattern = new("B", false, [new(.3, default, new(0, 2), [])]), Scale = 2, Rotation = .2,
            PatternOrigin = new(1, 2), PatternColour = 0xff0000ff, Boundary = a.Boundary with { WidthScale = 2 } };
        foreach (var sectioner in new[] { false, true })
        {
            LeaseEntry<PreparedScene> Styled(SectionStyleSnapshot style) => new(new PreparedScene("admission", original.Value.TransportLeaves.Select(l => l with
            { Geometry = l.Geometry.Share(), Section = l.Section with { FromSectioner = sectioner, Style = sectioner ? a : style,
                LayerWidth = style.Boundary.WidthScale, LayerColour = style.PatternColour } }).ToList(), new(), .001));
            ViewRequest[] Views(SectionStyleSnapshot style) => [Box() with { Cut = Box().Cut! with { SectionerStyle = sectioner ? style : null } }, Resolve("Top")];
            using var firstOwner = Styled(a); using var firstScene = firstOwner.Acquire();
            using var secondOwner = Styled(b); using var secondScene = secondOwner.Acquire();
            using var invalidOwner = Styled(b with { Scale = 0 }); using var invalidScene = invalidOwner.Acquire();
            using var pool = Pool(); using var cache = new DrawingCache { Workers = pool };
            using var first = Draw(cache, firstScene, Views(a)); var calls = NativeDrawing.HldCalls;
            using var second = Draw(cache, secondScene, Views(b), 2);
            Assert.Equal(0, cache.LastMissCount); Assert.Equal(calls, NativeDrawing.HldCalls);
            Assert.All(second.Views, v => Assert.True(v.Reused));
            Assert.All(second.Views[0].Regions, r => Assert.Equal("B", r.Region.Style.Pattern!.Name));
            using var invalid = Draw(cache, invalidScene, Views(b with { Scale = 0 }), 3);
            Assert.Equal(1, cache.LastMissCount); Assert.Empty(invalid.Views[0].Regions); Assert.True(invalid.Views[1].Reused);
            using var repaired = Draw(cache, secondScene, Views(b), 4);
            Assert.Equal(1, cache.LastMissCount); Assert.NotEmpty(repaired.Views[0].Regions); Assert.True(repaired.Views[1].Reused);
            using var freshCache = new DrawingCache { Workers = pool }; using var fresh = Draw(freshCache, secondScene, Views(b));
            Equal(fresh, repaired);
        }
    });

    [RhinoFact] public void RasterTransientFallbackRetriesWhileDeterministicViewErrorsRemainReusable() => host.Run(() =>
    {
        using var doc = Model(); using var scenes = new SceneCache(); using var scene = BaselineTests.Capture(doc, scenes);
        using var pool = Pool(); using var cache = new DrawingCache { Workers = pool };
        var raster = Resolve("SW", "visibility=raster", "hidden=on");
        var attempts = 0;
        var settings = new NativeSettings { MultipleThreads = false, RasterStarting = () => { if (++attempts == 1) throw new InvalidOperationException("injected transient Raster failure"); } };
        ViewRequest[] views = [raster, new("bad", default, "authored refusal")];
        using var failed = Draw(cache, scene, views, settings: settings);
        Assert.Null(failed.Views[0].Error); Assert.Equal(DrawingReuse.NonReusable, failed.Views[0].Reuse);
        Assert.False(failed.Views[0].RasterRan);
        using var recovered = Draw(cache, scene, views, 2, settings); Assert.Equal(1, cache.LastMissCount);
        Assert.Equal(2, attempts); Assert.True(recovered.Views[0].RasterRan); Assert.True(recovered.Views[1].Reused);
        using var repeat = Draw(cache, scene, views, 3, settings); Assert.Equal(0, cache.LastMissCount); Assert.Equal(2, attempts);
    });

    [RhinoFact] public void CancelDuringMissAndClearDuringMissKeepLeasesAndNeverRepopulateStaleJobs() => host.Run(() =>
    {
        using var doc = Model(); using var scenes = new SceneCache(); using var scene = BaselineTests.Capture(doc, scenes);
        using var pool = Pool(); using var cache = new DrawingCache { Workers = pool };
        ViewRequest[] seedViews = [Resolve("Top"), Resolve("Front")];
        using var seed = Draw(cache, scene, seedViews);
        ViewRequest[] changed = [Resolve("Right"), seedViews[1]];
        var previous = NativeDrawing.NativeStarting;
        using var cancel = new CancellationTokenSource();
        try
        {
            NativeDrawing.NativeStarting = cancel.Cancel;
            Assert.ThrowsAny<OperationCanceledException>(() => Draw(cache, scene, changed, 2, token: cancel.Token));
            NativeDrawing.NativeStarting = null;
            using (var previousSet = Draw(cache, scene, seedViews, 3)) Assert.Equal(0, cache.LastMissCount);
            NativeDrawing.NativeStarting = cache.Clear;
            using var cleared = Draw(cache, scene, changed, 4);
            Assert.Equal(1, cache.LastMissCount); Assert.True(cleared.Views[1].Reused);
            NativeDrawing.NativeStarting = null;
            using var retry = Draw(cache, scene, changed, 5); Assert.Equal(2, cache.LastMissCount);
            Equal(retry, cleared);
        }
        finally { NativeDrawing.NativeStarting = previous; }
    });

    [RhinoFact] public void PresentationFailureDoesNotReplaceTheCompletedSetOrLeakCopies() => host.Run(() =>
    {
        using var doc = Model(); using var scenes = new SceneCache(); using var scene = BaselineTests.Capture(doc, scenes);
        using var pool = Pool(); using var cache = new DrawingCache { Workers = pool };
        ViewRequest[] views = [Resolve("Top"), Resolve("Front")];
        using var seed = Draw(cache, scene, views);
        var before = DrawingMemory.Budget.RetainedBytes;
        ViewRequest[] changed = [Resolve("Right"), views[1]];
        Assert.Throws<ArgumentException>(() => cache.SolveAsync(scene.Share(), new(scene.Value.Revision, "views", "settings", 2), changed,
            new() { MultipleThreads = false }, [Plane.Unset], default).GetAwaiter().GetResult());
        Assert.Equal(before, DrawingMemory.Budget.RetainedBytes);
        using var repeat = Draw(cache, scene, views, 3); Assert.Equal(0, cache.LastMissCount);
        Equal(seed, repeat);
    });

    [RhinoFact] public void WorkerMissStaysOnWorkerAndCrashProducesCompleteFailureSetWithReusableSiblings() => host.Run(() =>
    {
        using var doc = Model(); using var scenes = new SceneCache(); using var scene = BaselineTests.Capture(doc, scenes);
        using var pool = Pool(true); using var cache = new DrawingCache { Workers = pool };
        ViewRequest[] views = [Resolve("Top"), Resolve("Front")];
        using var seed = Draw(cache, scene, views, settings: new()); Assert.Equal(2, cache.LastMissCount);
        Assert.All(seed.Views, v => Assert.Contains(v.Diagnostics, d => d.StartsWith("Worker:")));
        views[0] = Resolve("Right");
        using var changed = Draw(cache, scene, views, 2, new()); Assert.Equal(1, cache.LastMissCount);
        Assert.True(changed.Views[1].Reused); Assert.Contains(changed.Views[0].Diagnostics, d => d.StartsWith("Worker:"));
        Assert.DoesNotContain(changed.Views[1].Diagnostics, d => d.StartsWith("Worker:"));
        pool.SolvingView = (pid, _) => { using var owned = System.Diagnostics.Process.GetProcessById(pid); owned.Kill(); };
        views[0] = Resolve("Back");
        using var crashed = Draw(cache, scene, views, 3, new());
        Assert.True(crashed.Complete); Assert.Equal(2, crashed.Views.Count); Assert.NotNull(crashed.Views[0].Error);
        Assert.Equal(DrawingReuse.NonReusable, crashed.Views[0].Reuse); Assert.True(crashed.Views[1].Reused);
        pool.SolvingView = null;
        using var recovered = Draw(cache, scene, views, 4, new()); Assert.Equal(1, cache.LastMissCount);
        Assert.All(recovered.Views, v => Assert.Null(v.Error));
        using var freshCache = new DrawingCache { Workers = pool }; using var fresh = Draw(freshCache, scene, views, 5, new());
        Equal(fresh, recovered, false);
    });

    [RhinoFact] public void KeysAreStructuralAndSceneVerdictsReplayExplicitFailureStatus() => host.Run(() =>
    {
        using var doc = Model(); using var scenes = new SceneCache(); using var scene = BaselineTests.Capture(doc, scenes);
        var view = Box(); var settings = new NativeSettings();
        var key = ViewReuseKey.Create(scene.Value, view, settings);
        Assert.NotEqual(key, ViewReuseKey.Create(scene.Value, view with { Kind = ViewSourceKind.Rectangle }, settings));
        Assert.NotEqual(key, ViewReuseKey.Create(scene.Value, view, settings with { CullSources = false }));
        Assert.NotEqual(key, ViewReuseKey.Create(scene.Value, view with { Name = "one|two/three" }, settings));
        var sectioner = SectionStyleSnapshot.Default() with { HasStyle = true, Pattern = new("fallback", true, []), PatternColour = 0 };
        var sectioned = view with { Cut = view.Cut! with { SectionerStyle = sectioner } };
        LeaseEntry<PreparedScene> Coloured(bool split) => new(new PreparedScene("source colours", scene.Value.TransportLeaves.Select((l, i) => l with
        { Geometry = l.Geometry.Share(), Section = l.Section with { FromSectioner = true,
            Style = l.Section.Style with { ObjectColour = split && i == 0 ? 0xff0000ff : 0xff000000 } } }).ToList(), new(), .001));
        using var uniformOwner = Coloured(false); using var uniform = uniformOwner.Acquire();
        using var splitOwner = Coloured(true); using var split = splitOwner.Acquire();
        var uniformKey = ViewReuseKey.Create(uniform.Value, sectioned, settings);
        Assert.NotEqual(uniformKey, ViewReuseKey.Create(split.Value, sectioned, settings)); // Source-colour fallback changes compatibility.
        Assert.Equal(uniformKey, ViewReuseKey.Create(uniform.Value, sectioned with
        { Cut = sectioned.Cut! with { SectionerStyle = sectioner with { ObjectColour = 0xffff0000 } } }, settings)); // Sectioner object colour is overridden.
        using var verdicts = new SectionVerdictCache(); using var body = Brep.CreateFromBox(new BoundingBox(Point3d.Origin, new(1, 2, 3)));
        var computations = 0;
        for (var i = 0; i < 3; i++)
        {
            using var scope = new ReuseScope();
            var message = verdicts.LocalVerdict(body, .001, () => ++computations == 1 ? new SectionFailure("injected native failure", reusable: false).Message : "");
            Assert.Equal(i == 0 ? "injected native failure" : "", message); Assert.Equal(i != 0, scope.Reusable);
        }
        Assert.Equal(2, computations); // Failed native verdicts retry; they cannot poison this scene's next solve.
        using var deterministic = new ReuseScope(); _ = new SectionFailure("deterministic source refusal", reusable: true); Assert.True(deterministic.Reusable);
    });

    [RhinoFact] public void RealizationsCrossHostAndWorkerRoutesWithProvenanceAndCurrentSlots() => host.Run(() =>
    {
        using var doc = Model(); using var scenes = new SceneCache(); using var scene = BaselineTests.Capture(doc, scenes);
        using var pool = Pool(true); using var cache = new DrawingCache { Workers = pool };
        var top = Resolve("Top"); var front = Resolve("Front");
        using var local = Draw(cache, scene, [top], settings: new());
        Assert.Equal("host process", local.Views[0].Realization); Assert.Empty(pool.ProcessIds);
        using var set = Draw(cache, scene, [top, front], 2, new());
        Assert.Equal(1, cache.LastMissCount); Assert.True(set.Views[0].Reused);
        Assert.Equal("host process", set.Views[0].Realization); Assert.Equal("isolated worker", set.Views[1].Realization);
        using var single = Draw(cache, scene, [front], 3, new());
        Assert.Equal(0, cache.LastMissCount); Assert.Single(single.Views); Assert.Equal(3, single.Identity.Generation);
        Assert.True(single.Views[0].Reused); Assert.Equal("isolated worker", single.Views[0].Realization);
        using var freshCache = new DrawingCache { Workers = pool }; using var fresh = Draw(freshCache, scene, [front], 4, new());
        Equal(fresh, single, false);
        cache.Clear();
        using var independent = single.Views[0].Items[0].CopyGeometry(); Assert.True(independent.IsValid);
    });

    [RhinoFact] public void MemoryAccountingDistinguishesSharedSnapshotsFromActualWorkerCopies() => host.Run(() =>
    {
        var source = SourceSection.Plain with { Rule = new string('r', 4096), LayerPath = new string('l', 4096) };
        using var shared = new ViewDrawing(); using var copied = new ViewDrawing();
        using var line = new LineCurve(Point3d.Origin, new Point3d(10, 0, 0));
        for (var i = 0; i < 10; i++)
        {
            shared.Pieces.Add(new(line.DuplicateCurve(), new("source", [i], line) { Section = source }, LineClass.Visible));
            var duplicate = WorkerCodec.Decode<SourceSection>(WorkerCodec.Encode(source));
            copied.Pieces.Add(new(line.DuplicateCurve(), new("source", [i], line) { Section = duplicate }, LineClass.Visible));
        }
        Assert.True(DrawingMemory.Estimate(copied) >= DrawingMemory.Estimate(shared) + 9 * (source.Rule.Length + source.LayerPath.Length) * 2L);
    });
}
