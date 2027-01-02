using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using M2DPlus.Core;
using M2DPlus.Rhino.Services;
using M2DPlus.Rhino.Views;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Environment = System.Environment;
using Xunit;
using Xunit.Abstractions;

namespace M2DPlus.Rhino.Tests;

/// <summary>
/// What re-runs the component (owner request 2026-11-15, UX §5.1): every document change is made to a running GH
/// definition and the component's solves and native HLD calls are counted. Ellipsoids force native HLD (a sphere would be an exact analytic solid), so a visibility
/// re-solve shows as HLD calls. Headless documents may raise no Rhino events, so after each edit the watch's snapshot
/// check runs as well (it applies the same policy as the events).
/// </summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class RerunTests(RhinoHost host, ITestOutputHelper output)
{
    private static readonly Guid GrasshopperId = new("b45a29b1-4343-4035-989e-044e8580d9cf");
    private static Assembly Gha => Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "M2DPlus.Grasshopper.gha"));

    private sealed class Rig : IDisposable
    {
        public required RhinoDoc Rhino;
        public required GH_Document Gh;
        public required GH_Component Component;
        public required Guid Drawn, Other, ViewBox;
        public required int Walls, OtherLayer, Empty, Building;
        public DocumentWatch Watch => (DocumentWatch)Field("_watch")!;
        public int Solves => (int)Field("_solveCount")!;
        private FieldInfo Info(string name) => Component.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
        public object? Field(string name) => Info(name).GetValue(Component);
        public void Set(string name, object? value) => Info(name).SetValue(Component, value);
        public int Infos => Component.Params.Output[8].VolatileDataCount;
        public void Dispose()
        {
            Component.RemovedFromDocument(Gh); Gh.Dispose(); SceneCache.Shared.Clear(); Rhino.Dispose();
        }
    }

    /// <param name="layerName">Geometry is this layer-name text instead of a referenced object.</param>
    private static Rig Build(bool documentMode, string? layerName = null)
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("M2D_RHINO_TESTS"));
        if (Environment.GetEnvironmentVariable("M2D_EXPECT_RUNTIME") is { } expected)
            Assert.Equal(int.Parse(expected), Environment.Version.Major);
        var rhino = RhinoDoc.CreateHeadless(null); RhinoDoc.ActiveDoc = rhino;
        GH_Document.EnableSolutions = true;
        var building = rhino.Layers.Add("Building", Color.Black);
        var walls = rhino.Layers.Add(new Layer { Name = "Walls", ParentLayerId = rhino.Layers[building].Id, Color = Color.Black });
        var other = rhino.Layers.Add("Other", Color.Black);
        var empty = rhino.Layers.Add("Empty", Color.Black);
        Guid Sphere(Point3d centre, int layer)
        { using var brep = Ellipsoid(centre, 1); return rhino.Objects.AddBrep(brep, new ObjectAttributes { LayerIndex = layer }); }
        var drawn = Sphere(new Point3d(0, 0, 1), walls);
        var otherId = Sphere(new Point3d(4, 0, 1), other);
        // A plan view box above the model, referenced on V.
        var frame = rhino.Objects.AddSurface(new PlaneSurface(new Plane(new Point3d(-5, -5, 5), Vector3d.XAxis, Vector3d.YAxis), new Interval(0, 15), new Interval(0, 10)));
        Assert.True(Assert.Single(ViewBoxes.Validate(rhino, [frame])).Ok);
        var gh = new GH_Document { Enabled = true };
        var component = (GH_Component)Activator.CreateInstance(Gha.GetType("M2DPlus.Grasshopper.DrawingComponent", true)!)!;
        gh.AddObject(component, false);
        if (layerName is not null)
            ((Param_GenericObject)component.Params.Input[0]).PersistentData.Append(new GH_String(layerName));
        else if (!documentMode)
        {
            var reference = new GH_Brep(); reference.ReferenceID = drawn;
            ((Param_GenericObject)component.Params.Input[0]).PersistentData.Append(reference);
        }
        var view = new GH_Brep(); view.ReferenceID = frame;
        ((Param_GenericObject)component.Params.Input[1]).PersistentData.Append(view);
        gh.NewSolution(true, GH_SolutionMode.Silent);
        var rig = new Rig { Rhino = rhino, Gh = gh, Component = component, Drawn = drawn, Other = otherId, ViewBox = frame, Walls = walls, OtherLayer = other, Empty = empty, Building = building };
        // A failed initial drawing must release its document/watch before another test runs.
        try
        {
            Pump(rig, () => rig.Infos == 1);
            Assert.True(component.Params.Output[0].VolatileDataCount > 0, component.Message);
            return rig;
        }
        catch { rig.Dispose(); throw; }
    }

    private static void Pump(Rig rig, Func<bool> until, double seconds = 20)
    {
        var timer = Stopwatch.StartNew();
        while (!until() && timer.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            RhinoApp.Wait(); System.Windows.Forms.Application.DoEvents();
            if (rig.Gh.ScheduleDelay >= 0) rig.Gh.NewSolution(false, GH_SolutionMode.Silent);
            Thread.Sleep(5);
        }
        Assert.True(until(), $"{rig.Component.Message}; reruns={rig.Watch.Reruns}; last={rig.Watch.LastReason}");
    }

    [RhinoFact] public void ExplicitZeroToAutoDepthRecapturesSourcesBehindACroppedCut() => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        using var rig = Build(documentMode: false);
        // A rectangle has authored/auto depth; a view box would correctly ignore both.
        var view = (Param_GenericObject)rig.Component.Params.Input[1];
        view.PersistentData.Clear();
        view.PersistentData.Append(new GH_Rectangle(new Rectangle3d(new Plane(new Point3d(0, 0, 5), Vector3d.ZAxis),
            new Interval(-5, 10), new Interval(-5, 5))));
        view.ExpireSolution(false);
        void Depth(string value)
        {
            var settings = (Param_String)rig.Component.Params.Input[3];
            settings.PersistentData.Clear();
            settings.PersistentData.Append(new GH_String("farclip=noline"));
            settings.PersistentData.Append(new GH_String("depth=" + value));
            var solves = rig.Solves;
            settings.ExpireSolution(false); rig.Component.ExpireSolution(false);
            rig.Gh.NewSolution(false, GH_SolutionMode.Silent);
            Pump(rig, () => rig.Solves >= solves + 2 && rig.Infos == 1);
        }
        Depth("0");
        Assert.Equal(0, rig.Component.Params.Output[0].VolatileDataCount);
        var captures = SceneCapture.Captures;
        Depth("auto");
        Assert.Equal(captures + 1, SceneCapture.Captures);
        Assert.True(rig.Component.Params.Output[0].VolatileDataCount > 0);
    });

    /// <summary>Makes one edit and checks whether the component re-ran, and whether the re-run solved visibility again.</summary>
    private void Expect(Rig rig, string what, Action edit, bool rerun, bool? solved = null)
    {
        var solves = rig.Solves; var hld = NativeDrawing.HldCalls; var reruns = rig.Watch.Reruns;
        edit();
        rig.Watch.VerifyHostState();
        if (rerun) Pump(rig, () => rig.Solves >= solves + 2 && rig.Infos == 1);
        else
        {
            var quiet = Stopwatch.StartNew();
            while (quiet.Elapsed < TimeSpan.FromMilliseconds(600))
            { RhinoApp.Wait(); System.Windows.Forms.Application.DoEvents(); if (rig.Gh.ScheduleDelay >= 0) rig.Gh.NewSolution(false, GH_SolutionMode.Silent); Thread.Sleep(5); }
        }
        var calls = NativeDrawing.HldCalls - hld;
        output.WriteLine($"{what}: solves +{rig.Solves - solves}, HLD calls +{calls}, watch re-runs +{rig.Watch.Reruns - reruns} ({rig.Watch.LastReason}); ignored {rig.Watch.Ignored}; scope {rig.Watch.Scope?.ObjectCount}");
        if (rerun) Assert.True(rig.Solves > solves, what + ": expected a re-run");
        else
        {
            Assert.True(rig.Solves == solves, $"{what}: unexpected re-run ({rig.Watch.LastReason})");
            Assert.Equal(0, calls);
            Assert.Equal(1, rig.Infos);
        }
        if (solved is { } s) Assert.True(s ? calls > 0 : calls == 0, $"{what}: HLD calls +{calls}, expected {(s ? "some" : "none")}");
    }

    private static void Attributes(RhinoDoc doc, Guid id, Action<ObjectAttributes> change)
    {
        var obj = doc.Objects.FindId(id); var attributes = obj.Attributes.Duplicate(); change(attributes);
        Assert.True(doc.Objects.ModifyAttributes(obj, attributes, true));
    }
    private static void LayerVisible(RhinoDoc doc, int index, bool visible)
    {
        var layer = doc.Layers[index]; layer.IsVisible = visible; doc.Layers.Modify(layer, index, true);
    }
    private static Guid AddSphere(RhinoDoc doc, Point3d centre, ObjectAttributes attributes)
    { using var brep = Ellipsoid(centre, .5); return doc.Objects.AddBrep(brep, attributes); }
    private static Brep Ellipsoid(Point3d centre, double radius)
    {
        using var surface = NurbsSurface.CreateFromSphere(new Sphere(centre, radius));
        Assert.True(surface.Transform(Transform.Scale(new Plane(centre, Vector3d.XAxis, Vector3d.YAxis), 1, 1, 1.5)));
        return surface.ToBrep();
    }

    [RhinoFact] public void WithGeometryGivenVisibilityAndViewportChangesNeverReRun() => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        using var rig = Build(documentMode: false);
        var doc = rig.Rhino;
        Expect(rig, "hide the drawn object", () => doc.Objects.Hide(rig.Drawn, true), rerun: false);
        Expect(rig, "show the drawn object", () => doc.Objects.Show(rig.Drawn, true), rerun: false);
        Expect(rig, "turn its layer off", () => LayerVisible(doc, rig.Walls, false), rerun: false);
        Expect(rig, "turn its layer on", () => LayerVisible(doc, rig.Walls, true), rerun: false);
        Expect(rig, "hide another object", () => doc.Objects.Hide(rig.Other, true), rerun: false);
        Expect(rig, "turn another layer off", () => LayerVisible(doc, rig.OtherLayer, false), rerun: false);
        Expect(rig, "per-viewport layer visibility", () =>
        { var layer = doc.Layers[rig.Walls]; layer.SetPerViewportVisible(Guid.NewGuid(), false); doc.Layers.Modify(layer, rig.Walls, true); }, rerun: false);
        Expect(rig, "hide in one detail", () => Attributes(doc, rig.Drawn, a => a.AddHideInDetailOverride(Guid.NewGuid())), rerun: false);
        Expect(rig, "lock the drawn object", () => doc.Objects.Lock(rig.Drawn, true), rerun: false);
        Expect(rig, "other user text", () => Attributes(doc, rig.Drawn, a => a.SetUserString("note", "x")), rerun: false);
        Expect(rig, "another object's colour", () => Attributes(doc, rig.Other, a => { a.ColorSource = ObjectColorSource.ColorFromObject; a.ObjectColor = Color.Red; }), rerun: false);
        Expect(rig, "delete another object", () => doc.Objects.Delete(rig.Other, true), rerun: false);
        Expect(rig, "add an object", () => AddSphere(doc, new Point3d(8, 0, 1), new ObjectAttributes { LayerIndex = rig.Walls }), rerun: false);
        Expect(rig, "hide the view box", () => doc.Objects.Hide(rig.ViewBox, true), rerun: false);
        Expect(rig, "show the view box", () => doc.Objects.Show(rig.ViewBox, true), rerun: false);
        Expect(rig, "no document change (a camera or display-mode change raises none)", () => { }, rerun: false);
        // The $M2D Views front-face index only reads the document: refreshing it never re-runs the component.
        Expect(rig, "front-face fill refresh", () => { using var faces = new ViewBoxFaceIndex(doc); faces.Refresh(); Assert.NotEmpty(faces.Faces); }, rerun: false);
        // Real changes to the referenced input and to the view object do re-run.
        Expect(rig, "colour of the drawn object", () => Attributes(doc, rig.Drawn, a => { a.ColorSource = ObjectColorSource.ColorFromObject; a.ObjectColor = Color.Blue; }), rerun: true, solved: false);
        Expect(rig, "rename the drawn object (Key labels)", () => Attributes(doc, rig.Drawn, a => a.Name = "Column A"), rerun: true, solved: false);
        Expect(rig, "view box setting m2d.hidden", () => Attributes(doc, rig.ViewBox, a => a.SetUserString("m2d.hidden", "off")), rerun: true, solved: true);
        Expect(rig, "move the drawn object", () => doc.Objects.Transform(rig.Drawn, Transform.Translation(0, 1, 0), true), rerun: true, solved: true);
    });

    /// <summary>Owner decision 2026-11-15: a layer name selects every object on matching layers whatever its visibility,
    /// so hiding, showing and switching those layers (or a parent) never re-run; joining or leaving the selection does.</summary>
    [RhinoFact] public void LayerNameGeometryIgnoresVisibilityButFollowsMembership() => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        using var rig = Build(documentMode: false, layerName: "Walls");
        var doc = rig.Rhino;
        Expect(rig, "hide an object on the layer", () => Assert.True(doc.Objects.Hide(rig.Drawn, true)), rerun: false);
        Expect(rig, "show it", () => Assert.True(doc.Objects.Show(rig.Drawn, true)), rerun: false);
        Expect(rig, "turn the layer off", () => LayerVisible(doc, rig.Walls, false), rerun: false);
        Expect(rig, "turn the layer on", () => LayerVisible(doc, rig.Walls, true), rerun: false);
        Expect(rig, "turn the parent layer off", () => LayerVisible(doc, rig.Building, false), rerun: false);
        Expect(rig, "turn the parent layer on", () => LayerVisible(doc, rig.Building, true), rerun: false);
        Expect(rig, "per-viewport layer visibility", () =>
        { var layer = doc.Layers[rig.Walls]; layer.SetPerViewportVisible(Guid.NewGuid(), false); doc.Layers.Modify(layer, rig.Walls, true); }, rerun: false);
        Expect(rig, "hide in one detail", () => Attributes(doc, rig.Drawn, a => a.AddHideInDetailOverride(Guid.NewGuid())), rerun: false);
        Expect(rig, "add an object on another layer", () => AddSphere(doc, new Point3d(8, 4, 1), new ObjectAttributes { LayerIndex = rig.OtherLayer }), rerun: false);
        Expect(rig, "hide an object on another layer", () => Assert.True(doc.Objects.Hide(rig.Other, true)), rerun: false);
        Expect(rig, "show it", () => Assert.True(doc.Objects.Show(rig.Other, true)), rerun: false);
        // Membership and content changes re-run, hidden objects included.
        Guid added = Guid.Empty;
        Expect(rig, "add a hidden object on the layer", () =>
        { added = AddSphere(doc, new Point3d(8, 0, 1), new ObjectAttributes { LayerIndex = rig.Walls }); Assert.True(doc.Objects.Hide(added, true)); }, rerun: true, solved: true);
        Assert.Contains(rig.Component.Params.Output[10].VolatileData.AllData(true).Cast<GH_String>(), k => k.Value.Contains("Walls"));
        Expect(rig, "move an object onto the layer", () => Attributes(doc, rig.Other, a => a.LayerIndex = rig.Walls), rerun: true, solved: true);
        Expect(rig, "move it off again", () => Attributes(doc, rig.Other, a => a.LayerIndex = rig.OtherLayer), rerun: true, solved: true);
        Expect(rig, "edit an object on the layer", () => doc.Objects.Transform(rig.Drawn, Transform.Translation(0, 1, 0), true), rerun: true, solved: true);
        Expect(rig, "colour of an object on the layer", () => Attributes(doc, rig.Drawn, a => { a.ColorSource = ObjectColorSource.ColorFromObject; a.ObjectColor = Color.Red; }), rerun: true, solved: false);
        Expect(rig, "delete the hidden object on the layer", () => Assert.True(doc.Objects.Delete(doc.Objects.FindId(added), true, ignoreModes: true)), rerun: true, solved: true);
    });

    [RhinoFact] public void DocumentModeFollowsModelVisibilityButNeverViewportChanges() => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        using var rig = Build(documentMode: true);
        var doc = rig.Rhino;
        Expect(rig, "per-viewport layer visibility", () =>
        { var layer = doc.Layers[rig.Walls]; layer.SetPerViewportVisible(Guid.NewGuid(), false); doc.Layers.Modify(layer, rig.Walls, true); }, rerun: false);
        Expect(rig, "hide in one detail", () => Attributes(doc, rig.Drawn, a => a.AddHideInDetailOverride(Guid.NewGuid())), rerun: false);
        Expect(rig, "lock an object", () => Assert.True(doc.Objects.Lock(rig.Drawn, true)), rerun: false);
        Expect(rig, "turn an empty layer off", () => LayerVisible(doc, rig.Empty, false), rerun: false);
        Expect(rig, "add a hidden object", () => { var id = AddSphere(doc, new Point3d(8, 0, 1), new ObjectAttributes { LayerIndex = rig.OtherLayer }); doc.Objects.Hide(id, true); }, rerun: false);
        Expect(rig, "add a baked M2D+ object", () =>
        {
            var attributes = new ObjectAttributes { LayerIndex = rig.Walls }; attributes.SetUserString("m2d.class", "visible");
            doc.Objects.AddLine(new Line(new Point3d(0, 0, 0), new Point3d(1, 0, 0)), attributes);
        }, rerun: false);
        Expect(rig, "hide the view box", () => doc.Objects.Hide(rig.ViewBox, true), rerun: false);
        Expect(rig, "show the view box", () => doc.Objects.Show(rig.ViewBox, true), rerun: false);
        Expect(rig, "front-face fill refresh", () => { using var faces = new ViewBoxFaceIndex(doc); faces.Refresh(); }, rerun: false);
        Expect(rig, "no document change", () => { }, rerun: false);
        Expect(rig, "colour of a drawn object", () => Attributes(doc, rig.Other, a => { a.ColorSource = ObjectColorSource.ColorFromObject; a.ObjectColor = Color.Red; }), rerun: true, solved: false);
        Expect(rig, "hide a drawn object", () => Assert.True(doc.Objects.Hide(rig.Other, true)), rerun: true, solved: true);
        Expect(rig, "show it again", () => Assert.True(doc.Objects.Show(rig.Other, true)), rerun: true);
        Expect(rig, "turn a layer with objects off", () => LayerVisible(doc, rig.OtherLayer, false), rerun: true);
        Expect(rig, "turn it on", () => LayerVisible(doc, rig.OtherLayer, true), rerun: true);
        Expect(rig, "add a visible object", () => AddSphere(doc, new Point3d(8, 4, 1), new ObjectAttributes { LayerIndex = rig.Walls }), rerun: true, solved: true);
    });

    /// <summary>A clipping plane that a text names gives the drawing its place and, to objects set to "by clipping plane", its section style.</summary>
    /// <param name="wrapped">The text comes inside a wrapper, as from some scripts.</param>
    [RhinoTheory] [InlineData(false)] [InlineData(true)] public void ANamedClippingPlaneReRunsForItsPlaceItsStyleAndItsEnd(bool wrapped) => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        using var rig = Build(documentMode: false); var doc = rig.Rhino; var solves = rig.Solves;
        var pattern = doc.HatchPatterns.Add(new HatchPattern { Name = "Grey", FillType = HatchPatternFillType.Solid });
        SectionStyle Style(bool boundary) => new() { HatchIndex = pattern, BoundaryVisible = boundary };
        bool Boundary() => Assert.Single(Assert.Single(((DrawingBatch)rig.Field("_drawing")!).Views).Regions).Region.Style.Boundary.Visible;
        var plane = doc.Objects.AddClippingPlane(new Plane(new Point3d(0, 0, 1), Vector3d.ZAxis), 10, 10, Guid.Empty);
        Attributes(doc, plane, a => { a.Name = "Plan"; a.LayerIndex = rig.Empty; a.SectionAttributesSource = ObjectSectionAttributesSource.FromLayer; });
        Attributes(doc, rig.Drawn, a => a.SectionAttributesSource = ObjectSectionAttributesSource.FromSectioner);
        var view = (Param_GenericObject)rig.Component.Params.Input[1]; view.PersistentData.Clear(); view.PersistentData.Append(wrapped ? new GH_ObjectWrapper("Plan") : new GH_String("Plan")); view.ExpireSolution(true);
        Pump(rig, () => rig.Solves >= solves + 2 && rig.Infos == 1);

        void LayerStyle(bool boundary) { var layer = doc.Layers[rig.Empty]; layer.SetCustomSectionStyle(Style(boundary)); doc.Layers.Modify(layer, rig.Empty, true); }
        Expect(rig, "a style for the plane's layer", () => LayerStyle(false), rerun: true); Assert.False(Boundary());
        Expect(rig, "another style for the plane's layer", () => LayerStyle(true), rerun: true); Assert.True(Boundary());
        Expect(rig, "edit the hatch pattern", () => doc.HatchPatterns.Rename(pattern, "Dark"), rerun: true);
        var captures = SceneCapture.Captures;
        Expect(rig, "a style of the plane's own", () => Attributes(doc, plane, a => { a.SectionAttributesSource = ObjectSectionAttributesSource.FromObject; a.SetCustomSectionStyle(Style(false)); }), rerun: true);
        Assert.False(Boundary());
        Expect(rig, "the plane back to its layer's style", () => Attributes(doc, plane, a => a.SectionAttributesSource = ObjectSectionAttributesSource.FromLayer), rerun: true);
        Assert.True(Boundary());
        Expect(rig, "the plane on a layer without a style", () => Attributes(doc, plane, a => a.LayerIndex = rig.OtherLayer), rerun: true);
        Assert.Equal(captures, SceneCapture.Captures); // only the view is read again
        Expect(rig, "the plane's colour", () => Attributes(doc, plane, a => { a.ColorSource = ObjectColorSource.ColorFromObject; a.ObjectColor = Color.Red; }), rerun: false);
        Expect(rig, "turn the plane's layer off", () => LayerVisible(doc, rig.OtherLayer, false), rerun: false);
        Expect(rig, "hide the plane", () => Assert.True(doc.Objects.Hide(plane, true)), rerun: false);
        Expect(rig, "delete the plane", () => Assert.True(doc.Objects.Delete(doc.Objects.FindId(plane), true, ignoreModes: true)), rerun: true);
        Assert.NotNull(Assert.Single(((DrawingBatch)rig.Field("_drawing")!).Views).Error);
    });

    [RhinoFact] public void PreviewColoursAreCapturedPerSourceWithoutASolve() => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        using var rig = Build(documentMode: true);
        var doc = rig.Rhino;
        var walls = doc.Layers[rig.Walls]; walls.Color = Color.FromArgb(0, 128, 0); doc.Layers.Modify(walls, rig.Walls, true);
        Attributes(doc, rig.Other, a => { a.ColorSource = ObjectColorSource.ColorFromObject; a.ObjectColor = Color.FromArgb(200, 0, 0); });
        rig.Watch.VerifyHostState();
        Pump(rig, () => Colours(rig) is { Count: > 0 } c && c.Count >= 2 && rig.Infos == 1);
        var hld = NativeDrawing.HldCalls;
        var colours = Colours(rig)!;
        Assert.Equal(Color.FromArgb(0, 128, 0).ToArgb(), unchecked((int)colours[rig.Drawn.ToString()]));
        Assert.Equal(Color.FromArgb(200, 0, 0).ToArgb(), unchecked((int)colours[rig.Other.ToString()]));
        // A layer colour change reaches the preview colours through the cached solve: no HLD call.
        walls = doc.Layers[rig.Walls]; walls.Color = Color.FromArgb(0, 0, 160); doc.Layers.Modify(walls, rig.Walls, true);
        rig.Watch.VerifyHostState();
        Pump(rig, () => Colours(rig) is { } c && c.TryGetValue(rig.Drawn.ToString(), out var argb) && unchecked((int)argb) == Color.FromArgb(0, 0, 160).ToArgb() && rig.Infos == 1);
        Assert.Equal(hld, NativeDrawing.HldCalls);
    });

    /// <summary>
    /// Owner feedback on beta.1: "changing settings should not trigger reloading objects". Every settings-like change
    /// (Settings input, Depth, Target, a menu default, a view object's m2d.* text) re-solves from the captured scene:
    /// no capture, no normalisation, no preparation when the retained volume is unchanged; only settings that affect visibility make HLD calls. A change to
    /// the Geometry input or to a drawn object reads the objects again.
    /// </summary>
    [RhinoFact] public void SettingsChangesReuseTheCapturedScene() => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        foreach (var documentMode in new[] { false, true })
        {
            using var rig = Build(documentMode);
            var doc = rig.Rhino;
            var c = rig.Component;
            void Rerun(string what, Action edit, bool capture, bool? solved)
            {
                var solves = rig.Solves; var captures = SceneCapture.Captures; var normalised = SceneCapture.Normalisations;
                var prepared = PreparedScene.TotalPreparations; var hld = NativeDrawing.HldCalls;
                edit();
                rig.Watch.VerifyHostState();
                if (rig.Gh.ScheduleDelay < 0) c.ExpireSolution(true);
                Pump(rig, () => rig.Solves >= solves + 2 && rig.Infos == 1 && c.Message.Contains("drawing", StringComparison.Ordinal));
                var row = $"{(documentMode ? "document" : "referenced")} | {what} | captures +{SceneCapture.Captures - captures} | normalised +{SceneCapture.Normalisations - normalised} | " +
                    $"prepared +{PreparedScene.TotalPreparations - prepared} | HLD +{NativeDrawing.HldCalls - hld}";
                output.WriteLine(row);
                Assert.True((SceneCapture.Captures - captures) == (capture ? 1 : 0), row);
                if (!capture)
                {
                    Assert.True(SceneCapture.Normalisations == normalised, row);
                    Assert.True(PreparedScene.TotalPreparations == prepared, row);
                }
                if (solved is { } s) Assert.True(s ? NativeDrawing.HldCalls > hld : NativeDrawing.HldCalls == hld, row);
            }
            void Text(int input, string? text)
            {
                var param = (Grasshopper.Kernel.IGH_Param)c.Params.Input[input];
                dynamic persistent = param.GetType().GetProperty("PersistentData")!.GetValue(param)!;
                persistent.Clear();
                if (text is not null) persistent.Append(new GH_String(text));
                param.ExpireSolution(true);
            }
            Rerun("Settings: hidden = off (visibility)", () => Text(3, "hidden = off"), capture: false, solved: true);
            Rerun("Settings: tangents = on (visibility)", () => Text(3, "tangents = on"), capture: false, solved: true);
            Rerun("Settings: min visible = 0.1 (presentation)", () => Text(3, "tangents = on\nmin visible = 0.1"), capture: false, solved: false);
            Rerun("Depth: 8 (a view box keeps its own)", () => Text(4, "8"), capture: false, solved: false);
            Rerun("Source without Target (remark, in place)", () =>
            {
                var source = (Param_Plane)c.Params.Input[5];
                source.PersistentData.Clear(); source.PersistentData.Append(new GH_Plane(Plane.WorldXY));
                source.ExpireSolution(true);
            }, capture: false, solved: false);
            Assert.Contains(c.RuntimeMessages(GH_RuntimeMessageLevel.Remark), m => m.Contains("without Target", StringComparison.Ordinal));
            Rerun("Target: a plane", () =>
            {
                var target = (Param_Plane)c.Params.Input[2];
                target.PersistentData.Clear(); target.PersistentData.Append(new GH_Plane(new Plane(new Point3d(50, 0, 0), Vector3d.ZAxis)));
                target.ExpireSolution(true);
            }, capture: false, solved: false);
            Rerun("Source: offset and tilted plane (presentation)", () =>
            {
                var source = (Param_Plane)c.Params.Input[5];
                source.PersistentData.Clear(); source.PersistentData.Append(new GH_Plane(new Plane(new Point3d(3, 4, 5), Vector3d.YAxis, Vector3d.ZAxis)));
                source.ExpireSolution(true);
            }, capture: false, solved: false);
            Assert.Equal(1, c.Params.Output[7].VolatileDataCount);
            Assert.NotEmpty(c.Params.Output[10].VolatileData.AllData(true));
            var keys = c.Params.Output[10].VolatileData.AllData(true).Cast<GH_String>().Select(k => k.Value).ToArray();
            var frameBefore = ((GH_Rectangle)c.Params.Output[7].VolatileData.AllData(true).Single()).Value;
            Rerun("Source: edit below display precision (presentation)", () =>
            {
                var source = (Param_Plane)c.Params.Input[5];
                source.PersistentData.Clear(); source.PersistentData.Append(new GH_Plane(new Plane(new Point3d(3, 4 + 1e-8, 5), Vector3d.YAxis, Vector3d.ZAxis)));
                source.ExpireSolution(true);
            }, capture: false, solved: false);
            var frameAfter = ((GH_Rectangle)c.Params.Output[7].VolatileData.AllData(true).Single()).Value;
            Assert.InRange(frameBefore.Center.DistanceTo(frameAfter.Center), .9e-8, 1.1e-8);
            Assert.Equal(keys, c.Params.Output[10].VolatileData.AllData(true).Cast<GH_String>().Select(k => k.Value));
            Assert.Contains("Placement: Source", ((GH_String)c.Params.Output[8].VolatileData.AllData(true).Single()).Value);
            Rerun("Menu: scale 1:50", () => ((dynamic)c).Ui.Execute("set:scale=1:50", false), capture: false, solved: false);
            Rerun("Menu: seams on (visibility)", () => ((dynamic)c).Ui.Execute("set:seams=on", false), capture: false, solved: true);
            Rerun("View box: m2d.fade = on", () => Attributes(doc, rig.ViewBox, a => a.SetUserString("m2d.fade", "on")), capture: false, solved: false);
            Rerun("View box: moved (its capture volume changes)", () => doc.Objects.Transform(rig.ViewBox, Transform.Translation(0, 0, .25), true), capture: true, solved: true);
            Rerun("Drawn object moved", () => doc.Objects.Transform(rig.Drawn, Transform.Translation(0, .5, 0), true), capture: true, solved: true);
            if (!documentMode)
                Rerun("Geometry input: another object", () =>
                {
                    var geometry = (Param_GenericObject)c.Params.Input[0];
                    var reference = new GH_Brep(); reference.ReferenceID = rig.Other;
                    geometry.PersistentData.Append(reference); geometry.ExpireSolution(true);
                }, capture: true, solved: true);
        }
    });

    /// <summary>The end of a job wakes the UI thread: its drawing comes without the timer, which is there for the progress. How long the next
    /// change waits follows from what a drawing takes, not from how quickly a kept one is presented again.</summary>
    [RhinoFact] public void AFinishedDrawingShowsWithoutTheTimerAndSetsTheWaitOfTheNextChange() => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        using var rig = Build(documentMode: false);
        void Change(Action edit)
        {
            var solves = rig.Solves; var job = rig.Field("_running");
            edit(); rig.Watch.VerifyHostState();
            Pump(rig, () => rig.Field("_running") != job); ((System.Windows.Forms.Timer)rig.Field("_timer")!).Interval = 600_000;
            Pump(rig, () => rig.Solves >= solves + 2 && rig.Infos == 1);
        }
        rig.Set("_debounce", StageTimes.LongestDebounce);
        Change(() => Attributes(rig.Rhino, rig.ViewBox, a => a.SetUserString("m2d.fade", "on"))); Assert.Equal(StageTimes.LongestDebounce, rig.Field("_debounce"));
        Change(() => rig.Rhino.Objects.Transform(rig.Drawn, Transform.Translation(0, .5, 0), true)); Assert.InRange((int)rig.Field("_debounce")!, 0, StageTimes.LongestDebounce - 1);

        // A wake-up that was still on its way, or that comes from work which a later change made useless, does not cut the wait of that change short.
        var captures = SceneCapture.Captures; rig.Set("_debounce", 600_000); var epoch = rig.Field("_epoch");
        void Wake() => rig.Component.GetType().GetMethod("Wake", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(rig.Component, [epoch]);
        Wake(); rig.Rhino.Objects.Transform(rig.Drawn, Transform.Translation(0, .5, 0), true); rig.Watch.VerifyHostState(); rig.Gh.NewSolution(false, GH_SolutionMode.Silent); Wake();
        Assert.True(((System.Windows.Forms.Timer)rig.Field("_timer")!).Enabled);
        var waiting = Stopwatch.StartNew(); while (waiting.ElapsedMilliseconds < 300) { RhinoApp.Wait(); System.Windows.Forms.Application.DoEvents(); Thread.Sleep(5); }
        Assert.Equal(captures, SceneCapture.Captures);
    });

    [RhinoFact] public void ARemovedComponentTakesWhatM2DPlusKeptWithIt() => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId)); using var rig = Build(documentMode: true); var solves = rig.Solves;
        var settings = (Param_String)rig.Component.Params.Input[3]; settings.PersistentData.Append(new GH_String("visibility=m2d")); settings.ExpireSolution(true);
        Pump(rig, () => rig.Solves >= solves + 2 && rig.Infos == 1);
        var store = SceneCache.Shared.CompletedVerdicts; var kept = store.KeptDrawings(rig.Rhino.RuntimeSerialNumber, store.Epoch)!; Assert.Equal(1, kept.Views);
        rig.Component.RemovedFromDocument(rig.Gh); Assert.Equal(0, kept.Views);
    });

    [RhinoFact] public void MovingAnOutsideObjectIntoACropRerunsTheActualComponent() => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        using var rig = Build(documentMode: true);
        var id = Guid.Empty;
        Expect(rig, "add outside the crop", () => id = AddSphere(rig.Rhino, new Point3d(40, 0, 1), new ObjectAttributes { LayerIndex = rig.Walls }), rerun: true);
        var info = ((GH_String)rig.Component.Params.Output[8].VolatileData.AllData(true).Single()).Value;
        Assert.Contains("excluded 1 object outside the view boxes before capture", info);
        Expect(rig, "move into the crop", () => rig.Rhino.Objects.Transform(id, Transform.Translation(-38, 0, 0), true), rerun: true, solved: true);
        info = ((GH_String)rig.Component.Params.Output[8].VolatileData.AllData(true).Single()).Value;
        Assert.Contains("excluded 0 objects outside the view boxes before capture", info);
    });

    private static IReadOnlyDictionary<string, uint>? Colours(Rig rig)
    {
        var sources = rig.Component.GetType().GetField("_drawingSources", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(rig.Component);
        return (IReadOnlyDictionary<string, uint>?)sources?.GetType().GetProperty("Colours")!.GetValue(sources);
    }
}
