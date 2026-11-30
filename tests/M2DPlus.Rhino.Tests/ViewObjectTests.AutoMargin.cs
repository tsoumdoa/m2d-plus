using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using M2DPlus.Core;
using M2DPlus.Core.Sections;
using M2DPlus.Core.Views;
using M2DPlus.Rhino.Sections;
using M2DPlus.Rhino.Services;
using M2DPlus.Rhino.Views;
using Rhino;
using Rhino.Geometry;
using Xunit;

namespace M2DPlus.Rhino.Tests;

public sealed partial class ViewObjectTests
{
    [RhinoTheory]
    [InlineData("deep unrelated refusal")]
    [InlineData("successful back contact")]
    [InlineData("near-plane uncertainty")]
    [InlineData("invalid style")]
    public void BackFaceRemarkRequiresAnActualFarPlaneUncertainRefusal(string scenario) => host.Run(() =>
    {
        using var doc = Document(UnitSystem.Millimeters);
        using GeometryBase geometry = scenario == "deep unrelated refusal"
            ? Mesh.CreateFromPlane(Plane.WorldZX, new Interval(-1, 1), new Interval(-1, 1), 1, 1)
            : SmallSolid(scenario == "successful back contact" ? "box" : "sphere");
        using var cache = new SceneCache();
        using var scene = BaselineTests.Capture(doc, cache, [new CaptureInput(geometry, [0], "control")]);
        var front = scenario == "deep unrelated refusal" ? 0 : scenario == "near-plane uncertainty" ? .95 : 5;
        var depth = scenario switch { "deep unrelated refusal" => 20, "successful back contact" => 6, "near-plane uncertainty" => 1.98, _ => 6.03 };
        var view = ViewRequest.Parse(new Box(new Plane(new Point3d(0, 0, front), Vector3d.ZAxis),
            new Interval(-5, 5), new Interval(-5, 5), new Interval(-depth, 0)));
        view = view with { Settings = Settings.Resolve([new("control", "Control", view.Kind, true, 10, Tol, depth)],
            [["farclip=noline\nbeyond=off"]], DocumentUnits.Millimetres).Views[0] };
        var sources = scene.Value.Prepare(default).ToArray();
        if (scenario == "invalid style")
            sources = sources.Select(s => s with { Section = s.Section with { Style = s.Section.Style with { HasStyle = true, Scale = 0 } } }).ToArray();
        using var drawing = SectionDrawing.Solve(scene.Value, sources, view, new(), default);
        Assert.Null(drawing.Error);
        Assert.DoesNotContain("back face is closer", drawing.Info);
        Assert.DoesNotContain(ViewNotices.For(drawing), n => n.Text.Contains("back face is closer", StringComparison.Ordinal));
        if (scenario == "successful back contact")
        {
            // The back face exactly contacts the cube and its physical clip succeeds.
            Assert.DoesNotContain("Section clip failed", drawing.Info);
            Assert.NotEmpty(drawing.Items);
        }
        else
        {
            Assert.Contains("Section clip failed", drawing.Info);
            Assert.Contains(scenario switch
            {
                "deep unrelated refusal" => "Open mesh visibility trim/cap is unsupported",
                "near-plane uncertainty" => "No trustworthy halfspace certificate",
                _ => "Invalid resolved hatch scale"
            }, drawing.Info);
        }
    });

    [RhinoTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AuthoringUsesTheSuppliedDocumentWhenAnotherDocumentIsActive(bool create) => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        using var doc = Document(UnitSystem.Inches);
        const double unit = .001 / .0254;
        doc.ModelAbsoluteTolerance = .001 * unit;
        using var sphere = SmallSolid("sphere");
        Assert.True(sphere.Transform(Transform.Scale(Point3d.Origin, unit))); doc.Objects.AddBrep(sphere);
        using var other = Document(UnitSystem.Millimeters); other.ModelAbsoluteTolerance = .5;
        using var restoreActive = new Cleanup(() => RhinoDoc.ActiveDoc = doc);
        // Authoring can target a non-active document. Keep solving disabled: this
        // oracle checks authored geometry and never changes the active document.
        using var gh = new GH_Document { Enabled = false };
        var component = NewComponent(gh);
        using var cleanup = new Cleanup(() => { component.RemovedFromDocument(gh); SceneCache.Shared.Clear(); });
        dynamic ui = ((dynamic)component).Ui;
        ui.Commit(ui.State.With("tolerance", "0.2 mm"), "authoring tolerance", false);
        Guid id;
        if (create)
        {
            using var viewport = new global::Rhino.DocObjects.ViewportInfo { IsParallelProjection = true };
            viewport.SetCameraLocation(new Point3d(0, 0, 20 * unit)); viewport.SetCameraDirection(-Vector3d.ZAxis); viewport.SetCameraUp(Vector3d.YAxis);
            viewport.SetFrustum(-5 * unit, 5 * unit, -5 * unit, 5 * unit, unit, 100 * unit);
            var result = (ViewObjectResult)Gha.GetType("M2DPlus.Grasshopper.UI.ViewObjects", true)!.GetMethod("CreateFrom")!
                .Invoke(null, [component.Params.Input[1], doc, viewport, null])!;
            Assert.True(result.Ok, result.Message); id = result.Id;
        }
        else
        {
            id = PlanSurface(doc, 5 * unit, -5 * unit, -5 * unit, 5 * unit, 5 * unit);
            ((Param_GenericObject)component.Params.Input[1]).PersistentData.Append(new GH_Brep(id));
            Assert.True(Assert.Single(Run("views-validate", component, doc)).Ok);
        }
        var cut = ViewRequest.Parse(id, doc).Cut!;
        var back = cut.Plane.Origin - cut.Plane.Normal * cut.SourceDepth!.Value;
        // 10 * 0.2 mm clearance behind the sphere at z=-1 mm, in inches.
        Assert.Equal(-3, back.Z / unit, 8);
        Assert.Equal(other.RuntimeSerialNumber, RhinoDoc.ActiveDoc.RuntimeSerialNumber);
    });

    [RhinoTheory]
    [InlineData("mm", .001)]
    [InlineData("in", .0254)]
    [InlineData("m", 1)]
    public void NewViewportBoxesReserveBothFaceMarginsAtKnownTolerance(string unitName, double metresPerUnit) => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        using var doc = Document(unitName switch { "mm" => UnitSystem.Millimeters, "in" => UnitSystem.Inches, _ => UnitSystem.Meters });
        var unit = .001 / metresPerUnit; // one physical millimetre
        doc.ModelAbsoluteTolerance = .001 * unit;
        using var sphere = SmallSolid("sphere");
        Assert.True(sphere.Transform(Transform.Scale(Point3d.Origin, unit))); doc.Objects.AddBrep(sphere);
        using var gh = new GH_Document { Enabled = true };
        var component = NewComponent(gh);
        using var cleanup = new Cleanup(() => { component.RemovedFromDocument(gh); SceneCache.Shared.Clear(); });
        dynamic ui = ((dynamic)component).Ui;
        ui.Commit(ui.State.With("tolerance", "0.2 mm"), "authoring tolerance", false);
        using var viewport = new global::Rhino.DocObjects.ViewportInfo { IsParallelProjection = true };
        viewport.SetCameraLocation(new Point3d(0, 0, 20 * unit)); viewport.SetCameraDirection(-Vector3d.ZAxis); viewport.SetCameraUp(Vector3d.YAxis);
        viewport.SetFrustum(-5 * unit, 5 * unit, -5 * unit, 5 * unit, unit, 100 * unit);
        var created = (ViewObjectResult)Gha.GetType("M2DPlus.Grasshopper.UI.ViewObjects", true)!.GetMethod("CreateFrom")!
            .Invoke(null, [component.Params.Input[1], doc, viewport, null])!;
        Assert.True(created.Ok, created.Message);
        var cut = ViewRequest.Parse(created.Id, doc).Cut!;
        // Independent sphere extrema are z=-1..1; reserve 10 * 0.2 mm on each side.
        Assert.Equal(3, cut.Plane.Origin.Z / unit, 8);
        Assert.Equal(6, cut.SourceDepth!.Value / unit, 8);
        var info = SolveAutoMargin(gh, component);
        Assert.True(component.Params.Output[0].VolatileDataCount > 0, info);
        Assert.DoesNotContain("Section clip failed", info);
    });

    [RhinoTheory]
    [InlineData("sphere", "mm", .001)]
    [InlineData("ellipsoid", "mm", .001)]
    [InlineData("box", "mm", .001)]
    [InlineData("sphere", "in", .0254)]
    [InlineData("ellipsoid", "in", .0254)]
    [InlineData("box", "in", .0254)]
    [InlineData("sphere", "m", 1)]
    [InlineData("ellipsoid", "m", 1)]
    [InlineData("box", "m", 1)]
    public void FreshAutoBoxesDrawSmallSolidsAtDefaultTolerance(string shape, string unitName, double metresPerUnit) => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        using var doc = Document(unitName switch { "mm" => UnitSystem.Millimeters, "in" => UnitSystem.Inches, _ => UnitSystem.Meters });
        var unit = .001 / metresPerUnit;
        doc.ModelAbsoluteTolerance = .001 * unit;
        using var solid = SmallSolid(shape);
        Assert.True(solid.Transform(Transform.Scale(Point3d.Origin, unit)));
        var source = doc.Objects.AddBrep(solid);
        var frame = PlanSurface(doc, 5 * unit, -5 * unit, -5 * unit, 5 * unit, 5 * unit);
        Assert.True(Assert.Single(ViewBoxes.Validate(doc, [frame])).Ok);
        var request = ViewRequest.Parse(frame, doc);
        // Analytic solids occupy z=-1..1 (ellipsoid -1.5..1.5). The new
        // authored back face must reserve ten effective default tolerances.
        var clearance = request.Cut!.SourceDepth!.Value / unit - (shape == "ellipsoid" ? 6.5 : 6);
        Assert.InRange(clearance, 1 - 1e-10, 1 + 1e-10);
        using var gh = new GH_Document { Enabled = true };
        var component = AutoMarginComponent(gh, source, frame);
        using var cleanup = new Cleanup(() => { component.RemovedFromDocument(gh); SceneCache.Shared.Clear(); });
        var info = SolveAutoMargin(gh, component);
        Assert.True(component.Params.Output[0].VolatileDataCount > 0, info);
        Assert.DoesNotContain("Section clip failed", info);
        Assert.DoesNotContain("back face is closer", info);
    });

    [RhinoTheory]
    [InlineData(false, 6.03)]
    [InlineData(true, 6.03)]
    [InlineData(false, 5.95)] // back face 0.05 mm inside the geometry: the other side of the uncertainty band
    [InlineData(true, 5.95)]
    public void ExistingShortBoxKeepsItsDepthAndExplainsTheBackFaceRefusalOnce(bool rotated, double authoredDepth) => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        using var doc = Document(UnitSystem.Millimeters);
        using var sphere = SmallSolid("sphere");
        var rotation = Transform.Rotation(.6, new Vector3d(1, 2, 3), Point3d.Origin);
        if (rotated) Assert.True(sphere.Transform(rotation));
        var source = doc.Objects.AddBrep(sphere);
        // Two sources provoke two refusals, but only one actionable remark.
        doc.Objects.AddBrep(sphere);
        var frame = PlanSurface(doc, 5, -5, -5, 5, 5);
        if (rotated) frame = doc.Objects.Transform(frame, rotation, true);
        Assert.True(Assert.Single(ViewBoxes.Validate(doc, [frame], DepthChoice.Of(authoredDepth))).Ok);
        var depth = ReadDepth(doc, frame).Depth;
        Assert.False(Assert.Single(ViewBoxes.Validate(doc, [frame])).Changed);
        Assert.Equal(depth, ReadDepth(doc, frame).Depth);
        using var gh = new GH_Document { Enabled = true };
        var component = AutoMarginComponent(gh, source, frame, documentMode: true);
        using var cleanup = new Cleanup(() => { component.RemovedFromDocument(gh); SceneCache.Shared.Clear(); });
        var info = SolveAutoMargin(gh, component);
        Assert.Equal(depth, ReadDepth(doc, frame).Depth);
        Assert.Equal(0, component.Params.Output[0].VolatileDataCount);
        Assert.Contains("Section clip failed", info);
        const string message = "The view box's back face is closer to the geometry than the drawing tolerance.";
        Assert.Equal(1, info.Split(message, StringSplitOptions.None).Length - 1);
        var remark = Assert.Single(component.RuntimeMessages(GH_RuntimeMessageLevel.Remark), m => m.Contains(message, StringComparison.Ordinal));
        Assert.Contains("Deepen the box", remark);
        Assert.Contains("tolerance=document", remark);
        Assert.Contains("farclip=none", remark);
        foreach (var remedy in new[] { "tolerance=document", "farclip=none" })
        {
            var settings = (Param_String)component.Params.Input[3];
            settings.PersistentData.Clear(); settings.PersistentData.Append(new GH_String(remedy));
            settings.ExpireSolution(false); component.ExpireSolution(false);
            info = SolveAutoMargin(gh, component);
            Assert.True(component.Params.Output[0].VolatileDataCount > 0, info);
            Assert.DoesNotContain(message, info);
            Assert.Equal(depth, ReadDepth(doc, frame).Depth);
        }
    });

    [RhinoTheory]
    [InlineData("object", 5)]
    [InlineData("menu", 3)]
    [InlineData("input", 2)]
    public void ConversionUsesTheKnownToleranceWithComponentPrecedence(string origin, double margin) => host.Run(() =>
    {
        Assert.True(global::Rhino.PlugIns.PlugIn.LoadPlugIn(GrasshopperId));
        using var doc = Document(UnitSystem.Millimeters);
        using var sphere = SmallSolid("sphere");
        var source = doc.Objects.AddBrep(sphere);
        var frame = PlanSurface(doc, 5, -5, -5, 5, 5);
        var attributes = doc.Objects.FindId(frame).Attributes.Duplicate();
        attributes.SetUserString("m2d.tolerance", origin == "menu" ? "default" : "0.5 mm");
        Assert.True(doc.Objects.ModifyAttributes(frame, attributes, true));
        using var gh = new GH_Document { Enabled = true };
        var component = AutoMarginComponent(gh, source, frame);
        using var cleanup = new Cleanup(() => { component.RemovedFromDocument(gh); SceneCache.Shared.Clear(); });
        dynamic ui = ((dynamic)component).Ui;
        // Commit menu state without solving an unconverted request. Input wins
        // over the object's 0.5 mm; the object wins over the menu's 0.3 mm.
        ui.Commit(ui.State.With("tolerance", "0.3 mm"), "authoring tolerance", false);
        if (origin == "input") ((Param_String)component.Params.Input[3]).PersistentData.Append(new GH_String("tolerance=0.2 mm"));
        Assert.True(Assert.Single(Run("views-validate", component, doc)).Ok);
        Assert.Equal(6 + margin, ReadDepth(doc, frame).Depth, 8);
        var info = SolveAutoMargin(gh, component);
        // Coarse explicit tolerances may lose small silhouettes inside native HLD;
        // this oracle checks authoring clearance, without claiming native visibility.
        Assert.DoesNotContain("Section clip failed", info);
    });

    private static Brep SmallSolid(string shape)
    {
        if (shape == "box") return new BoundingBox(new Point3d(-1, -1, -1), new Point3d(1, 1, 1)).ToBrep();
        using var surface = NurbsSurface.CreateFromSphere(new Sphere(Point3d.Origin, 1));
        if (shape == "ellipsoid") Assert.True(surface.Transform(Transform.Scale(Plane.WorldXY, 1, 1, 1.5)));
        return surface.ToBrep();
    }

    private static GH_Component AutoMarginComponent(GH_Document gh, Guid source, Guid view, bool documentMode = false)
    {
        GH_Document.EnableSolutions = true;
        var component = NewComponent(gh);
        if (!documentMode) ((Param_GenericObject)component.Params.Input[0]).PersistentData.Append(new GH_Brep(source));
        ((Param_GenericObject)component.Params.Input[1]).PersistentData.Append(new GH_Brep(view));
        return component;
    }

    private static string SolveAutoMargin(GH_Document gh, GH_Component component)
    {
        gh.NewSolution(false, GH_SolutionMode.Silent);
        GrasshopperTests.PumpUntil(() => component.Params.Output[8].VolatileDataCount == 1, () => component.Message,
            () => { if (gh.ScheduleDelay >= 0) gh.NewSolution(false, GH_SolutionMode.Silent); });
        return ((GH_String)Assert.Single(component.Params.Output[8].VolatileData.AllData(true))).Value;
    }
}
