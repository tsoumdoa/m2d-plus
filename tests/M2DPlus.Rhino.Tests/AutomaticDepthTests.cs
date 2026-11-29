using System.Reflection;
using Grasshopper.Kernel;
using M2DPlus.Core;
using M2DPlus.Rhino.Services;
using M2DPlus.Rhino.Views;
using Rhino;
using Rhino.Geometry;
using Xunit;

namespace M2DPlus.Rhino.Tests;

[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class AutomaticDepthTests(RhinoHost host)
{
    // Rhino structs must not be fields: discovery runs before the Rhino.Inside resolver.
    private static BoundingBox Bounds => new(Point3d.Origin, new Point3d(2, 3, 4));

    // Exercise GH's actual settings/depth resolution without asynchronous publication or HLD.
    private static ViewRequest[] Resolve(BoundingBox bounds, double documentTolerance, string settings,
        params ViewRequest[] views)
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "M2DPlus.Grasshopper.gha"));
        var type = assembly.GetType("M2DPlus.Grasshopper.DrawingComponent", true)!;
        var component = (GH_Component)Activator.CreateInstance(type)!;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        type.GetField("_views", flags)!.SetValue(component, views);
        var contexts = views.Select((v, i) => new ViewSettingsContext(i.ToString(), v.Name, v.Kind,
            v.Cut is not null, 0, documentTolerance,
            v.Kind is ViewSourceKind.Box or ViewSourceKind.ClippingPlane ? v.Cut?.SourceDepth : null)).ToArray();
        var contextField = type.GetField("_context", flags)!;
        contextField.SetValue(component, Activator.CreateInstance(contextField.FieldType,
            [contexts, new IReadOnlyList<string>[] { new[] { settings } }, DocumentUnits.Millimetres]));
        var result = (SettingsResolution)type.GetMethod("ResolveViewSettings", flags)!.Invoke(component, [bounds])!;
        Assert.False(result.HasErrors);
        return views.Select((v, i) => v with { Settings = result.Views[i] }).ToArray();
    }

    [RhinoTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void DefaultToleranceAutoDepthKeepsEntireMillimetreBox(bool threaded, bool authoredFront) => host.Run(() =>
    {
        using var document = RhinoDoc.CreateHeadless(null);
        document.ModelUnitSystem = UnitSystem.Millimeters;
        document.ModelAbsoluteTolerance = .001;
        using var box = Brep.CreateFromBox(Bounds);
        using var cache = new SceneCache();
        using var scene = BaselineTests.Capture(document, cache, [new(box, [0], "box")]);
        var source = authoredFront ? ViewRequest.Parse(new Plane(new Point3d(0, 0, 5), Vector3d.ZAxis)) : ViewRequest.Parse("Top");
        var view = Assert.Single(Resolve(scene.Value.Bounds, document.ModelAbsoluteTolerance,
            "farclip=noline\nbeyond=off\nmin visible=off", source));
        Assert.Equal(.1, view.Settings!.Tolerance);
        Assert.Equal(6, view.Settings.Depth, 12);
        var frame = view.Resolve(scene.Value.Bounds, view.Settings.Tolerance);
        Assert.Equal(5, frame.Plane.OriginZ, 12);
        Assert.Equal(-1, (frame.Plane.Origin - frame.Plane.Normal * view.Settings.Depth).Z, 12);
        Assert.All(Bounds.GetCorners(), p => Assert.True(-frame.Plane.DistanceTo(p) < view.Settings.Depth - view.Settings.Tolerance));
        using var drawing = NativeDrawing.SolveAsync(scene.Share(), new(scene.Value.Revision, view.Revision, "auto-depth", 1),
            [view], new() { MultipleThreads = threaded }, default).GetAwaiter().GetResult();
        var result = Assert.Single(drawing.Views);
        Assert.Null(result.Error);
        Assert.Equal(4, result.Items.Count);
        Assert.Empty(result.Regions);
        Assert.Equal(frame.Plane, result.Frame.Plane);
    });

    [RhinoTheory]
    [InlineData(.001, "", .1)]
    [InlineData(.5, "", .5)]
    [InlineData(.001, "tolerance=document", .001)]
    [InlineData(.001, "tolerance=0.2 mm", .2)]
    [InlineData(.5, "tolerance=0.001 mm", .001)]
    public void GhNativeAndPreviewAgreeOnAutoFramesAndBackLimits(double documentTolerance, string settings, double effective) => host.Run(() =>
    {
        var plane = new Plane(new Point3d(0, 0, 3), Vector3d.ZAxis);
        var named = ViewRequest.Parse("Top") with { Kind = ViewSourceKind.NamedView,
            Named = new(new Plane(new Point3d(0, 0, 100), Vector3d.ZAxis), new(-10, 10), new(-10, 10)) };
        var views = Resolve(Bounds, documentTolerance, settings, ViewRequest.Parse("Top"), ViewRequest.Parse("Front"),
            ViewRequest.Parse(new Vector3d(-1, 2, -3)), named, ViewRequest.Parse(plane));
        foreach (var view in views)
        {
            Assert.Equal(effective, view.Settings!.Tolerance);
            var ghFrame = view.Resolve(Bounds, effective);
            var native = ViewSourceCull.ResolveView(view, Bounds, documentTolerance);
            Assert.Equal(ghFrame, native.Resolve(Bounds, effective));
            var preview = ViewPreview.For(view, Bounds, documentTolerance)!;
            Assert.Equal(ghFrame, preview.Frame);
            Assert.Equal(view.Settings.Depth, preview.Depth);
            Assert.All(Bounds.GetCorners(), p => Assert.True(-ghFrame.Plane.DistanceTo(p) < preview.Depth - effective));
            Assert.Equal(view.SceneDepth(Bounds, effective), view.Settings.Depth);
        }
    });

    [RhinoFact]
    public void ChangingToleranceReframesAutoDepthWithoutReusingPreviousSettings() => host.Run(() =>
    {
        var fine = Assert.Single(Resolve(Bounds, .001, "tolerance=document", ViewRequest.Parse("Top")));
        var coarse = Assert.Single(Resolve(Bounds, .001, "", fine));
        Assert.Equal(.1, coarse.Settings!.Tolerance);
        Assert.Equal(6, coarse.Settings.Depth, 12);
        Assert.NotEqual(fine.Settings!.VisibilityKey(), coarse.Settings.VisibilityKey());
        var styled = Assert.Single(Resolve(Bounds, .001, "scale=1:50", coarse));
        Assert.Equal(coarse.Settings.VisibilityKey(), styled.Settings!.VisibilityKey());
        Assert.Equal(coarse.Settings.Depth, styled.Settings.Depth);
    });

    [RhinoFact]
    public void ExplicitDepthAndCaptureMarginsKeepTheirResolvedMeaning() => host.Run(() =>
    {
        var plane = new Plane(new Point3d(0, 0, 4), Vector3d.ZAxis);
        var box = ViewRequest.Parse(new Box(plane, new(-1, 1), new(-1, 1), new(-4, 0)));
        var views = Resolve(Bounds, .001, "depth=2 mm", ViewRequest.Parse("Top"), ViewRequest.Parse(plane), box);
        Assert.Equal(2, views[0].Settings!.Depth);
        Assert.Equal(2, views[1].Settings!.Depth);
        Assert.Equal(4, views[2].Settings!.Depth); // Box geometry wins over a Settings depth.
        foreach (var view in views)
        {
            var native = ViewSourceCull.ResolveView(view, Bounds, .001);
            Assert.Equal(view.Settings!.Depth, native.Cut!.SourceDepth);
            Assert.Equal(view.Settings.Depth, ViewPreview.For(view, Bounds, .001)!.Depth);
        }
        var volumes = new CaptureVolumes([views[2]], Bounds, .001);
        Assert.True(volumes.Enabled);
        // A 0.05 mm separation exceeds document tolerance but stays in drawing tolerance.
        foreach (var point in new[] { new Point3d(1.05, 0, 2), new Point3d(0, 0, 4.05), new Point3d(0, 0, -.05) })
            Assert.False(volumes.Outside(new(point, point), null, null, null, false));
        Assert.True(volumes.Outside(new(new Point3d(1.2, 0, 2), new Point3d(1.2, 0, 2)), null, null, null, false));
        var fine = Assert.Single(Resolve(Bounds, .001, "tolerance=document", box));
        Assert.NotEqual(volumes.Revision, new CaptureVolumes([fine], Bounds, .001).Revision);
    });
}
