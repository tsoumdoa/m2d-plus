using M2DPlus.Core;
using M2DPlus.Rhino.Services;
using M2DPlus.Rhino.Views;
using Rhino;
using Rhino.Geometry;
using Xunit;

namespace M2DPlus.Rhino.Tests;

[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class NamedViewPreviewTests(RhinoHost host)
{
    [RhinoTheory]
    [InlineData(true, true, 2)]
    [InlineData(true, false, 2)]
    [InlineData(false, true, 2)]
    [InlineData(false, false, 2)]
    [InlineData(true, true, 20)]
    [InlineData(true, false, 20)]
    [InlineData(false, true, 20)]
    [InlineData(false, false, 20)]
    public void EffectiveCropAndDepthMatchTheDrawing(bool storedCrop, bool crop, double depth) => host.Run(() =>
    {
        using var doc = RhinoDoc.CreateHeadless(null);
        doc.ModelUnitSystem = UnitSystem.Millimeters;
        doc.ModelAbsoluteTolerance = .001;
        var bounds = new BoundingBox(Point3d.Origin, new Point3d(2, 3, 4));
        using var box = Brep.CreateFromBox(bounds);
        using var cache = new SceneCache();
        using var scene = BaselineTests.Capture(doc, cache, [new(box, [], "box")]);
        var named = new NamedFrame(new Plane(new Point3d(0, 0, 100), Vector3d.ZAxis),
            new(-10, 10), new(-15, 15), storedCrop);
        var settings = Settings.Resolve([new("named", "named", ViewSourceKind.NamedView, false, 25, .001)],
            [[$"crop={(crop ? "auto" : "off")}\ndepth={depth} mm\ntolerance=0.2 mm\nbeyond=off\nmin visible=off"]],
            DocumentUnits.Millimetres);
        Assert.False(settings.HasErrors);
        var view = new ViewRequest("named", -Vector3d.ZAxis)
        { Kind = ViewSourceKind.NamedView, Named = named, Settings = settings.Views[0] };
        var preview = ViewPreview.For(view, scene.Value)!;
        Assert.NotNull(preview);
        Assert.Equal(depth, preview.Depth);
        Assert.Equal(6, preview.Frame.Plane.OriginZ, 12); // Effective 0.2 mm tolerance, not the document's.
        Assert.Equal(crop ? named.X : depth == 2 ? new Interval(0, 2) : new Interval(-2, 4), preview.Frame.X);
        Assert.Equal(crop ? named.Y : depth == 2 ? new Interval(0, 3) : new Interval(-2, 5), preview.Frame.Y);
        Assert.All(preview.BackCorners, p => Assert.Equal(6 - depth, p.Z, 12));
        using var drawing = NativeDrawing.SolveAsync(scene.Share(), new(scene.Value.Revision, view.Revision, "preview", 1),
            [view], new() { MultipleThreads = false }, default).GetAwaiter().GetResult();
        var result = Assert.Single(drawing.Views);
        Assert.Null(result.Error);
        Assert.Equal(result.Frame, preview.Frame);
        Assert.Equal(result.Settings!.Depth, preview.Depth);
        Assert.Same(named, view.Named); // Resolving a preview does not mutate the captured source.
    });

    [RhinoFact]
    public void UncroppedDepthFrameUsesIndividualInputBounds() => host.Run(() =>
    {
        using var doc = RhinoDoc.CreateHeadless(null);
        doc.ModelUnitSystem = UnitSystem.Millimeters;
        doc.ModelAbsoluteTolerance = .001;
        using var front = Brep.CreateFromBox(new BoundingBox(Point3d.Origin, new Point3d(2, 3, 4)));
        using var rear = Brep.CreateFromBox(new BoundingBox(new Point3d(100, 0, -10), new Point3d(102, 3, -9)));
        using var cache = new SceneCache();
        using var scene = BaselineTests.Capture(doc, cache, [new(front, [], "front"), new(rear, [], "rear")]);
        var view = new ViewRequest("named", -Vector3d.ZAxis)
        {
            Kind = ViewSourceKind.NamedView,
            Named = new(new Plane(new Point3d(0, 0, 100), Vector3d.ZAxis), new(-10, 10), new(-15, 15)),
            Settings = Settings.Resolve([new("named", "named", ViewSourceKind.NamedView, false, 25, .001)],
                [["crop=off\ndepth=2 mm\ntolerance=0.2 mm\nbeyond=off\nmin visible=off"]], DocumentUnits.Millimetres).Views[0]
        };
        var preview = ViewPreview.For(view, scene.Value)!;
        Assert.Equal(new Interval(0, 2), preview.Frame.X);
        Assert.Equal(new Interval(0, 3), preview.Frame.Y);
        Assert.Equal(2, preview.Depth);
        using var drawing = NativeDrawing.SolveAsync(scene.Share(), new(scene.Value.Revision, view.Revision, "preview", 1),
            [view], new() { MultipleThreads = false }, default).GetAwaiter().GetResult();
        var result = Assert.Single(drawing.Views);
        Assert.Null(result.Error);
        Assert.Equal(result.Frame, preview.Frame);
    });
}
