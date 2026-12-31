using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using M2DPlus.Core;
using M2DPlus.Core.Bake;
using M2DPlus.Rhino.Services;
using M2DPlus.Rhino.Views;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using Xunit;
using Environment = System.Environment;

namespace M2DPlus.Rhino.Tests;

/// <summary>M2D+ beside the other plug-ins (Conduit+ overlays, DittoHopper isolation, HopperCode captures) and across
/// document switches: overlays stay in their own document, what a viewport shows never reaches a projection, nothing is
/// baked into another model, and a worker lost while idle costs no later drawing. Headless: pixels are not checked.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class SuiteCompatibilityTests(RhinoHost host)
{
    private static readonly Guid GrasshopperId = new("b45a29b1-4343-4035-989e-044e8580d9cf");

    private static RhinoDoc Model(double x = 0)
    {
        var doc = RhinoDoc.CreateHeadless(null);
        using var a = Brep.CreateFromBox(new BoundingBox(new Point3d(x, 0, 0), new Point3d(x + 2, 2, 2)));
        using var b = Brep.CreateFromBox(new BoundingBox(new Point3d(x + 1, 3, 1), new Point3d(x + 4, 5, 3)));
        doc.Objects.AddBrep(a); doc.Objects.AddBrep(b);
        return doc;
    }

    private static Guid AddViewBox(RhinoDoc doc, double x = 0)
    {
        using var box = ViewBoxes.Build(new Rectangle3d(new Plane(new Point3d(x - 1, -1, 5), Vector3d.ZAxis), new Interval(0, 8), new Interval(0, 8)), 6);
        var attributes = new ObjectAttributes { Name = "Plan" };
        ViewBoxes.WriteDefaults(attributes);
        return doc.Objects.AddExtrusion(box, attributes);
    }

    // ------------------------------------------------------------------ view box conduit

    [RhinoFact] public void ViewBoxTintComesFromTheMaterialOnBothSides() => host.Run(() =>
    {
        var conduit = new ViewBoxFaceConduit();
        var tint = Color.FromArgb(64, 217, 65, 43);
        var material = conduit.Material(tint);
        Assert.Same(material, conduit.Material(tint));
        var solid = Color.FromArgb(217, 65, 43).ToArgb();
        Assert.Equal(solid, material.Emission.ToArgb());
        Assert.Equal(solid, material.BackEmission.ToArgb());
        Assert.Equal(Color.Black.ToArgb(), material.Diffuse.ToArgb());
        Assert.Equal(Color.Black.ToArgb(), material.BackDiffuse.ToArgb());
        Assert.Equal(1 - tint.A / 255d, material.Transparency, 5);
        Assert.Equal(material.Transparency, material.BackTransparency, 5);
    });

    [RhinoFact] public void TheViewBoxConduitOnlyTouchesViewportsOfItsOwnDocument() => host.Run(() =>
    {
        using var mine = Model(); using var other = Model(); AddViewBox(mine);
        var conduit = new ViewBoxFaceConduit();
        Assert.Null(conduit.FacesFor(mine)); // nothing attached yet
        conduit.Attach(mine); conduit.Index!.Refresh();
        Assert.Single(conduit.FacesFor(mine)!.Faces);
        // Drawing and bounding box share this rule: a foreign view box must not stretch another viewport's clipping planes.
        Assert.Null(conduit.FacesFor(other));
        Assert.Null(conduit.FacesFor(null));
        conduit.Detach(mine.RuntimeSerialNumber);
    });

    [RhinoFact] public void TheViewBoxConduitFollowsDocumentSwitchesAndForgetsClosedDocuments() => host.Run(() =>
    {
        using var a = Model(); using var b = Model(); AddViewBox(a); AddViewBox(b);
        var conduit = new ViewBoxFaceConduit();
        for (var round = 0; round < 3; round++)
        {
            conduit.Attach(a); var first = conduit.Index!; first.Refresh();
            conduit.Attach(a); Assert.Same(first, conduit.Index); // the same document again keeps its index
            conduit.Attach(b); conduit.Index!.Refresh();
            Assert.NotSame(first, conduit.Index);
            Assert.Null(conduit.FacesFor(a)); Assert.Single(conduit.FacesFor(b)!.Faces);
            Assert.Empty(first.Faces); // released, not just hidden
            var touched = 0; first.Changed += () => touched++; first.Invalidate(); Assert.Equal(0, touched);
            conduit.Detach(a.RuntimeSerialNumber); // the document left behind closes: the current one is untouched
            Assert.Single(conduit.FacesFor(b)!.Faces);
            conduit.Detach(b.RuntimeSerialNumber);
            Assert.Null(conduit.Index); Assert.Null(conduit.FacesFor(b));
        }
    });

    // ------------------------------------------------------------------ projection

    [RhinoFact] public void ViewportStateNeverReachesAProjection() => host.Run(() =>
    {
        using var doc = Model(); var box = AddViewBox(doc);
        using var cache = new SceneCache(); using var watch = new DocumentWatch(doc);
        var view = ViewRequest.Parse(box, doc);
        view = view with { Settings = Settings.Resolve([new("v", view.Name, view.Kind, true, 6, doc.ModelAbsoluteTolerance, view.Cut!.SourceDepth)], [["hidden=on"]], DocumentUnits.Metres).Views[0] };
        var excluded = new HashSet<Guid> { box };
        LeaseEntry<PreparedScene>.Lease Capture(SceneCache scenes)
        {
            using var capture = new SceneCapture(doc, watch, null, scenes, excluded, new(Core.Watch.WatchMode.Document, null, [box]));
            while (!capture.Step(TimeSpan.FromSeconds(30))) { }
            return capture.Accept();
        }
        DrawingBatch Draw(PreparedScene scene) => NativeDrawing.SolveBorrowedAsync(scene, new(scene.Revision, view.Revision, "s", 1), [view], new(), default, null).GetAwaiter().GetResult();
        using var before = Capture(cache); using var control = Draw(before.Value);
        Assert.NotEmpty(control.Views[0].Items);
        watch.VerifyHostState(); var (generation, views, objects) = (watch.Generation, watch.ViewGeneration, doc.Objects.Count);
        var key = SceneCapture.InputKey(doc, null, excluded);

        // What HopperCode's viewport operations change: projection, camera and display mode, and a saved named view.
        var viewport = (doc.Views.FirstOrDefault() ?? doc.Views.Add("Suite", DefinedViewportProjection.Perspective, new Rectangle(0, 0, 320, 240), false)).ActiveViewport;
        viewport.SetProjection(DefinedViewportProjection.Left, "Left", true);
        viewport.SetCameraLocations(new Point3d(40, 40, 0), new Point3d(90, 90, 90));
        viewport.DisplayMode = DisplayModeDescription.FindByName("Ghosted");
        doc.NamedViews.Add("capture", viewport.Id);
        watch.VerifyHostState();
        Assert.Equal((generation, views, objects), (watch.Generation, watch.ViewGeneration, doc.Objects.Count));
        Assert.Equal(key, SceneCapture.InputKey(doc, null, excluded));
        // Read again from scratch, not from the cache.
        using var fresh = new SceneCache(); using var after = Capture(fresh); using var drawn = Draw(after.Value);
        Assert.Equal(before.Value.Revision, after.Value.Revision);
        Assert.Equal(before.Value.SourceCount, after.Value.SourceCount);
        HldFixtureComparison.Equal(control.Views[0], drawn.Views[0]);
    });

    // ------------------------------------------------------------------ component across documents

    private sealed class Rig : IDisposable
    {
        internal readonly GH_Document Gh = new() { Enabled = true };
        internal readonly GH_Component Component;
        internal Rig(Guid view)
        {
            Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
            GH_Document.EnableSolutions = true;
            var gha = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "M2DPlus.Grasshopper.gha"));
            Component = (GH_Component)Activator.CreateInstance(gha.GetType("M2DPlus.Grasshopper.DrawingComponent", true)!)!;
            Component.CreateAttributes();
            Gh.AddObject(Component, false);
            var reference = new GH_Brep(); reference.ReferenceID = view;
            View.PersistentData.Append(reference);
        }
        internal Param_GenericObject View => (Param_GenericObject)Component.Params.Input[1];
        internal IReadOnlyList<ViewPreview> Previews => (IReadOnlyList<ViewPreview>)Component.GetType().GetProperty("ViewPreviews")!.GetValue(Component)!;
        internal DocumentWatch? Watch => (DocumentWatch?)Component.GetType().GetField("_watch", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Component);
        internal BoundingBox Clipping => ((IGH_PreviewObject)Component).ClippingBox;
        internal bool Drawn => Component.Params.Output[8].VolatileDataCount == 1;
        internal void Solve(bool expire = false) => Gh.NewSolution(expire, GH_SolutionMode.Silent);
        internal void Pump(Func<bool> until) => GrasshopperTests.PumpUntil(until,
            () => $"{Component.Message}; {string.Join("; ", Component.RuntimeMessages(GH_RuntimeMessageLevel.Error))}", () => { if (Gh.ScheduleDelay >= 0) Solve(); });
        internal void Execute(string command)
        {
            var ui = Component.GetType().GetProperty("Ui")!.GetValue(Component)!;
            ui.GetType().GetMethod("Execute")!.Invoke(ui, [command, false]);
        }
        public void Dispose() { Component.RemovedFromDocument(Gh); Gh.Dispose(); SceneCache.Shared.Clear(); }
    }

    [RhinoFact] public void ClosingTheModelLeavesNoDrawingViewFrameOrClippingBoxBehind() => host.Run(() =>
    {
        var primary = RhinoDoc.ActiveDoc;
        var a = Model(100); RhinoDoc.ActiveDoc = a;
        using var rig = new Rig(AddViewBox(a, 100));
        try
        {
            rig.Solve(expire: true); rig.Pump(() => rig.Drawn);
            Assert.Single(rig.Previews); Assert.True(rig.Clipping.IsValid);
            var watch = rig.Watch!;
            using var b = Model(); RhinoDoc.ActiveDoc = b;
            a.Dispose(); watch.VerifyHostState(); // headless documents raise no close event
            Assert.True(watch.IsClosed);
            // At once, before Grasshopper solves again: the next viewport frame may come first.
            Assert.Empty(rig.Previews); Assert.False(rig.Clipping.IsValid);
            // And after it solves against the new model, where the referenced view box does not exist.
            rig.Solve(); rig.Pump(() => rig.Gh.ScheduleDelay < 0);
            Assert.Empty(rig.Previews); Assert.False(rig.Clipping.IsValid);
        }
        finally { a.Dispose(); RhinoDoc.ActiveDoc = primary; }
    });

    [RhinoFact] public void ARefusedInputRemovesThePreviousFrames() => host.Run(() =>
    {
        var primary = RhinoDoc.ActiveDoc;
        using var doc = Model(); RhinoDoc.ActiveDoc = doc;
        using var rig = new Rig(AddViewBox(doc));
        try
        {
            rig.Solve(expire: true); rig.Pump(() => rig.Drawn);
            Assert.True(rig.Clipping.IsValid);
            // A refused input: no drawing, and no frame of the previous run either.
            var targets = (Param_Plane)rig.Component.Params.Input[2];
            targets.PersistentData.Append(new GH_Plane(Plane.WorldXY)); targets.PersistentData.Append(new GH_Plane(Plane.WorldXY));
            targets.ExpireSolution(false); rig.Component.ExpireSolution(false);
            for (var i = 0; i < 2; i++) rig.View.PersistentData.Append(rig.View.PersistentData.get_FirstItem(false));
            rig.View.ExpireSolution(false); rig.Solve();
            Assert.Contains("Give 1 target", Assert.Single(rig.Component.RuntimeMessages(GH_RuntimeMessageLevel.Error)));
            Assert.Empty(rig.Previews);
        }
        finally { RhinoDoc.ActiveDoc = primary; }
    });

    [RhinoTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AnEmptiedViewLosesItsFrameEvenWhenRefilledWhilePaused(bool wired, bool nulls) => host.Run(() =>
    {
        var primary = RhinoDoc.ActiveDoc;
        using var doc = Model(); RhinoDoc.ActiveDoc = doc;
        using var rig = new Rig(AddViewBox(doc));
        try
        {
            var source = rig.View;
            if (wired)
            {
                source = new Param_GenericObject(); rig.Gh.AddObject(source, false);
                source.PersistentData.Append(rig.View.PersistentData.get_FirstItem(false));
                rig.View.PersistentData.Clear(); rig.View.AddSource(source);
            }
            var goo = source.PersistentData.get_FirstItem(false);
            rig.Solve(expire: true); rig.Pump(() => rig.Drawn);
            Assert.Single(rig.Previews);
            rig.Execute("autorun"); // paused
            rig.Component.ExpireSolution(false); rig.Solve();
            Assert.Single(rig.Previews); // an unrelated edit while paused keeps them
            source.PersistentData.Clear(); if (nulls) source.PersistentData.Append(null);
            source.ExpireSolution(false); rig.Solve();
            if (nulls) Assert.Equal(1, rig.View.VolatileDataCount);
            Assert.Empty(rig.Previews); Assert.False(rig.Clipping.IsValid);
            source.PersistentData.Clear(); source.PersistentData.Append(goo); source.ExpireSolution(false); rig.Solve();
            Assert.False(rig.Drawn); Assert.Empty(rig.Previews); Assert.False(rig.Clipping.IsValid);
        }
        finally { RhinoDoc.ActiveDoc = primary; }
    });

    [RhinoFact] public void WhileAnotherModelIsActiveNothingIsShownThereAndBakeGoesToTheDrawnModel() => host.Run(() =>
    {
        var primary = RhinoDoc.ActiveDoc;
        using var a = Model(100); using var b = Model(); RhinoDoc.ActiveDoc = a;
        using var rig = new Rig(AddViewBox(a, 100));
        try
        {
            rig.Solve(expire: true); rig.Pump(() => rig.Drawn);
            Assert.True(rig.Clipping.IsValid);
            var (inA, inB) = (a.Objects.Count, b.Objects.Count);
            // A viewport's own model decides; the active one only when there is no viewport.
            var inOther = rig.Component.GetType().GetMethod("InOtherModel", BindingFlags.NonPublic | BindingFlags.Instance)!;
            bool InOther(RhinoDoc? shown) => (bool)inOther.Invoke(rig.Component, [shown is null ? null :
                (shown.Views.FirstOrDefault() ?? shown.Views.Add("Suite", DefinedViewportProjection.Top, new Rectangle(0, 0, 320, 240), false)).ActiveViewport])!;
            Assert.Equal((false, true, false), (InOther(a), InOther(b), InOther(null)));
            RhinoDoc.ActiveDoc = b;
            Assert.Equal((false, true, true), (InOther(a), InOther(b), InOther(null)));
            Assert.False(rig.Clipping.IsValid);
            // Grasshopper's own Bake names the active model: refused, with a warning.
            var ids = new List<Guid>(); using var attributes = new ObjectAttributes();
            var layers = b.Layers.Count;
            rig.Component.BakeGeometry(b, ids); rig.Component.BakeGeometry(b, attributes, ids);
            Assert.Empty(ids); Assert.Equal((inA, inB, layers), (a.Objects.Count, b.Objects.Count, b.Layers.Count));
            Assert.Contains("Grasshopper Bake was skipped because it targeted a different model. The component's Bake command targets the drawn model.", rig.Component.RuntimeMessages(GH_RuntimeMessageLevel.Warning));
            rig.Execute("bake");
            Assert.Equal(inB, b.Objects.Count);
            Assert.True(a.Objects.Count > inA);
            RhinoDoc.ActiveDoc = a;
            Assert.True(rig.Clipping.IsValid); // still there on return
        }
        finally { RhinoDoc.ActiveDoc = primary; }
    });

    [RhinoFact] public void SwitchingBackAndForthWithCancelsPublishesOnlyTheActiveModel() => host.Run(() =>
    {
        var primary = RhinoDoc.ActiveDoc;
        using var a = Model(100); using var b = Model(); var viewA = AddViewBox(a, 100); var viewB = AddViewBox(b);
        RhinoDoc.ActiveDoc = a;
        using var rig = new Rig(viewA);
        try
        {
            for (var round = 0; round < 3; round++)
                foreach (var (doc, view, x) in new[] { (a, viewA, 100d), (b, viewB, 0d) })
                {
                    RhinoDoc.ActiveDoc = doc;
                    var reference = new GH_Brep(); reference.ReferenceID = view;
                    rig.View.PersistentData.Clear(); rig.View.PersistentData.Append(reference); rig.View.ExpireSolution(false);
                    rig.Solve();
                    // Cancel while it reads, then run again and finish.
                    rig.Execute("cancel"); Assert.False(rig.Drawn);
                    rig.Component.ExpireSolution(false); rig.Solve(); rig.Pump(() => rig.Drawn);
                    Assert.Equal(doc.RuntimeSerialNumber, rig.Watch!.DocumentSerial);
                    var lines = rig.Component.Params.Output[0].VolatileData.AllData(true).OfType<GH_Curve>().ToArray();
                    Assert.NotEmpty(lines);
                    Assert.All(lines, c => Assert.InRange(c.Value.GetBoundingBox(true).Center.X, x - 1, x + 7));
                }
        }
        finally { RhinoDoc.ActiveDoc = primary; }
    });

    private sealed class Barrier(Action<double> callback) : IProgress<double> { public void Report(double value) => callback(value); }

    [RhinoFact] public void ClosingTheModelDuringNativeWorkPublishesNothingIntoTheNextOne() => host.Run(() =>
    {
        // In-process route: the barrier sits in this process's native progress callback.
        var (primary, route) = (RhinoDoc.ActiveDoc, HostPlatform.OverrideForTests);
        HostPlatform.OverrideForTests = HostOs.MacOS;
        var a = Model(100); using var b = Model();
        using (var surface = NurbsSurface.CreateFromSphere(new Sphere(new Point3d(103, 3, 2), 1)))
        { surface.Transform(Transform.Scale(new Plane(new Point3d(103, 3, 2), Vector3d.ZAxis), 1, 1, 1.5)); using var curved = surface.ToBrep(); a.Objects.AddBrep(curved); }
        RhinoDoc.ActiveDoc = a;
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        using var rig = new Rig(AddViewBox(a, 100));
        NativeDrawing.NativeProgress = new Barrier(_ => { entered.Set(); release.Wait(TimeSpan.FromSeconds(20)); });
        try
        {
            rig.Solve(expire: true); rig.Pump(() => entered.IsSet);
            var watch = rig.Watch!;
            var job = (Task)rig.Component.GetType().GetField("_running", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(rig.Component)!;
            Assert.False(job.IsCompleted);
            RhinoDoc.ActiveDoc = b; a.Dispose(); watch.VerifyHostState();
            NativeDrawing.NativeProgress = null; release.Set();
            rig.Pump(() => job.IsCompleted); // the old job has reported, or not
            var settle = Stopwatch.StartNew(); rig.Pump(() => settle.Elapsed > TimeSpan.FromSeconds(1)); // several timer ticks
            // Whatever ran next read the new model, where the old view box does not exist: no line of the closed one.
            Assert.Empty(rig.Component.Params.Output[0].VolatileData.AllData(true));
            Assert.Empty(rig.Previews); Assert.False(rig.Clipping.IsValid);
        }
        finally { NativeDrawing.NativeProgress = null; release.Set(); HostPlatform.OverrideForTests = route; a.Dispose(); RhinoDoc.ActiveDoc = primary; }
    });

    // ------------------------------------------------------------------ workers

    private static WorkerOptions Options() => new()
    {
        Count = 1, HldWorkerLimit = 1,
        Directory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/M2DPlus.Worker/bin",
            new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net" + Environment.Version.Major + ".0-windows"))
    };

    [RhinoTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWorkerLostWhileIdleIsReplacedWithoutFailingAView(bool documentClosesFirst) => host.Run(() =>
    {
        using var doc = Model(); using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache);
        using var pool = new DrawingWorkerPool(Options());
        DrawingBatch Solve(long generation) => pool.SolveAsync(scene.Value, new(scene.Value.Revision, "v", "s", generation),
            [ViewRequest.Parse("Top")], new(), default).GetAwaiter().GetResult();
        using (var first = Solve(1)) Assert.Null(first.Views[0].Error);
        var pid = Assert.Single(pool.ProcessIds);
        using (var lost = Process.GetProcessById(pid)) { lost.Kill(true); Assert.True(lost.WaitForExit(10000)); }
        if (documentClosesFirst)
        {
            // Another model closing talks to every idle worker; a dead one is retired there instead of failing the notice.
            pool.ForgetDocumentAsync(uint.MaxValue).GetAwaiter().GetResult();
            Assert.Empty(pool.ProcessIds);
        }
        using var next = Solve(2);
        Assert.Null(next.Views[0].Error); Assert.NotEmpty(next.Views[0].Items);
        Assert.NotEqual(pid, Assert.Single(pool.ProcessIds));
    });

    [DllImport("ntdll.dll")] private static extern int NtSuspendProcess(IntPtr process);

    [RhinoFact] public void AStalledForgetDoesNotRetireAHealthySibling() => host.Run(() =>
    {
        if (WorkerMemoryPolicy.CpuLimit(Environment.ProcessorCount) < 2) return;
        using var doc = Model(); using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache);
        using var pool = new DrawingWorkerPool(Options() with { Count = 2, HldWorkerLimit = 2 });
        // Wait for both handshakes. A fast worker could otherwise finish both views and cancel its sibling's startup.
        using var ready = new System.Threading.Barrier(2);
        pool.AttemptingView = (_, _, _) =>
        {
            if (pool.LastSizing?.Count == 2) Assert.True(ready.SignalAndWait(TimeSpan.FromSeconds(30)));
        };
        using var first = pool.SolveAsync(scene.Value, new(scene.Value.Revision, "v", "s", 1),
            [ViewRequest.Parse("Top"), ViewRequest.Parse("Front")], new(), default).GetAwaiter().GetResult();
        Assert.All(first.Views, view => Assert.Null(view.Error));
        if (pool.LastSizing?.Count < 2) return; // This machine admitted only one worker.
        var pids = pool.ProcessIds;
        Assert.Equal(2, pids.Length);
        using var stalled = Process.GetProcessById(pids[0]);
        Assert.Equal(0, NtSuspendProcess(stalled.Handle));
        var forget = pool.ForgetDocumentAsync(doc.RuntimeSerialNumber);
        Assert.True(forget.Wait(TimeSpan.FromSeconds(45)));
        Assert.True(stalled.WaitForExit(5000));
        Assert.Equal(pids[1], Assert.Single(pool.ProcessIds));
    });

    [RhinoFact] public void ShuttingDownWhileAWorkerIsStuckForgettingADocumentLeavesNoWorker() => host.Run(() =>
    {
        using var doc = Model(); using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache);
        using var pool = new DrawingWorkerPool(Options());
        using (var first = pool.SolveAsync(scene.Value, new(scene.Value.Revision, "v", "s", 1), [ViewRequest.Parse("Top")], new(), default).GetAwaiter().GetResult())
            Assert.Null(first.Views[0].Error);
        using var worker = Process.GetProcessById(Assert.Single(pool.ProcessIds)); // this pool's own process
        Assert.Equal(0, NtSuspendProcess(worker.Handle));
        var forget = pool.ForgetDocumentAsync(doc.RuntimeSerialNumber);
        Assert.False(forget.Wait(500)); // the worker does not answer
        pool.Dispose();
        Assert.True(forget.Wait(TimeSpan.FromSeconds(15)));
        Assert.True(worker.WaitForExit(5000)); Assert.Empty(pool.ProcessIds);
    });

    [RhinoFact] public void ShuttingDownWhileAWorkerIsInUseRetiresItOnceItsHolderLetsGo() => host.Run(() =>
    {
        using var doc = Model(); using var cache = new SceneCache(); using var scene = BaselineTests.Capture(doc, cache);
        using var pool = new DrawingWorkerPool(Options());
        using (var first = pool.SolveAsync(scene.Value, new(scene.Value.Revision, "v", "s", 1), [ViewRequest.Parse("Top")], new(), default).GetAwaiter().GetResult())
            Assert.Null(first.Views[0].Error);
        using var worker = Process.GetProcessById(Assert.Single(pool.ProcessIds));
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var slot = ((Array)typeof(DrawingWorkerPool).GetField("_slots", Any)!.GetValue(pool)!).GetValue(0)!;
        var gate = (SemaphoreSlim)(slot.GetType().GetField("Gate", Any)?.GetValue(slot) ?? slot.GetType().GetProperty("Gate", Any)!.GetValue(slot))!;
        gate.Wait(); // a call that is about to finish normally and will not retire the worker itself
        try { pool.Dispose(); Assert.False(worker.HasExited); }
        finally { gate.Release(); }
        Assert.True(worker.WaitForExit(10000));
    });
}
