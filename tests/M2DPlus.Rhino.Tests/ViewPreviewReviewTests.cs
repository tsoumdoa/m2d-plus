using M2DPlus.Core;
using M2DPlus.Rhino.Services;
using M2DPlus.Rhino.Views;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Xunit;

namespace M2DPlus.Rhino.Tests;

[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class ViewPreviewReviewTests(RhinoHost host)
{
    private static ViewRequest SettingsFor(ViewRequest view, string text) => view with
    {
        Settings = Settings.Resolve([new("view", view.Name, view.Kind, view.Cut is not null, 25, .001, view.Cut?.SourceDepth)],
            [["tolerance=0.2 mm\nbeyond=off\nmin visible=off\n" + text]], DocumentUnits.Millimetres).Views[0]
    };

    private static RhinoDoc Document()
    {
        var doc = RhinoDoc.CreateHeadless(null);
        doc.ModelUnitSystem = UnitSystem.Millimeters;
        doc.ModelAbsoluteTolerance = .001;
        return doc;
    }

    private static void MatchesDrawing(LeaseEntry<PreparedScene>.Lease scene, ViewRequest view, ViewPreview preview)
    {
        using var drawing = NativeDrawing.SolveAsync(scene.Share(), new(scene.Value.Revision, view.Revision, "preview-review", 1),
            [view], new() { MultipleThreads = false }, default).GetAwaiter().GetResult();
        var result = Assert.Single(drawing.Views);
        Assert.Null(result.Error);
        Assert.Equal(result.Frame, preview.Frame);
        Assert.Equal(result.Settings!.Depth, preview.Depth);
    }

    [RhinoTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void UncroppedClippingAndSynthesizedDirectionCutsUseTheDrawingFrame(bool clipping) => host.Run(() =>
    {
        using var doc = Document();
        using var front = Brep.CreateFromBox(new BoundingBox(Point3d.Origin, new Point3d(2, 3, 4)));
        using var rear = Brep.CreateFromBox(new BoundingBox(new Point3d(100, 0, -10), new Point3d(102, 3, -9)));
        using var cache = new SceneCache();
        using var scene = BaselineTests.Capture(doc, cache, [new(front, [], "front"), new(rear, [], "rear")]);
        using var surface = new ClippingPlaneSurface(new Plane(new Point3d(0, 0, 6), Vector3d.ZAxis))
        { PlaneDepthEnabled = true, PlaneDepth = 2 };
        var view = SettingsFor(clipping ? ViewRequest.Parse(surface, doc) : ViewRequest.Parse("Top"), "depth=2 mm\nfarclip=noline");
        Assert.Null(view.Named);
        Assert.Equal(clipping, view.Cut is not null);
        Assert.NotNull(ViewSourceCull.ResolveView(view, scene.Value.Bounds, .001).Cut);
        var preview = ViewPreview.For(view, scene.Value)!;
        Assert.NotNull(preview);
        Assert.Equal(new BoundingBox(new Point3d(0, 0, 6), new Point3d(2, 3, 6)), preview.Frame.BoundingBox);
        Assert.Equal(2, preview.Frame.Width);
        Assert.Equal(3, preview.Frame.Height);
        Assert.Equal(6, preview.Frame.Plane.OriginZ, 12);
        Assert.All(preview.BackCorners, p => Assert.Equal(4, p.Z, 12));
        Assert.Equal(0, scene.Value.PreparationCount);
        MatchesDrawing(scene, view, preview);
    });

    [RhinoFact]
    public void RotatedCurvedBlockPreviewMatchesPreparedDrawingBounds() => host.Run(() =>
    {
        using var doc = Document();
        using var shape = new Sphere(new Point3d(.5, -.3, -1), 2).ToBrep();
        Assert.True(shape.Transform(Transform.Scale(Plane.WorldXY, 2, 1, .75)));
        var definition = doc.InstanceDefinitions.Add("curved-leaf", "", Point3d.Origin, [shape], [new ObjectAttributes()]);
        var transform = Transform.Translation(7, -2, -10) * Transform.Rotation(.73, new Vector3d(1, 2, 3), Point3d.Origin);
        doc.Objects.AddInstanceObject(definition, transform);
        using var cache = new SceneCache();
        using var scene = BaselineTests.Capture(doc, cache);
        var view = SettingsFor(ViewRequest.Parse(new Plane(new Point3d(0, 0, 20), Vector3d.ZAxis)), "depth=50 mm\nfarclip=noline");
        var preview = ViewPreview.For(view, scene.Value)!;
        Assert.Equal(0, scene.Value.PreparationCount);
        // Use one common input-bound realization: the two accurate Rhino APIs differ by one ULP here.
        var bounds = shape.GetBoundingBox(transform);
        Assert.Equal(bounds, Assert.Single(scene.Value.FrameBounds).Bounds);
        Assert.Equal(new Interval(bounds.Min.X, bounds.Max.X), preview.Frame.X);
        Assert.Equal(new Interval(bounds.Min.Y, bounds.Max.Y), preview.Frame.Y);
        MatchesDrawing(scene, view, preview);
    });

    [RhinoFact]
    public void CapturedBoundsAreSharedAcrossViewPreviewsWithoutPreparingGeometry() => host.Run(() =>
    {
        using var doc = Document();
        using var shape = Brep.CreateFromBox(new BoundingBox(Point3d.Origin, new Point3d(2, 3, 4)));
        using var cache = new SceneCache();
        using var scene = BaselineTests.Capture(doc, cache, [new(shape, [], "shape")]);
        using var shared = scene.Share();
        var captured = scene.Value.FrameBounds;
        Assert.Single(captured);
        Assert.Equal(new BoundingBox(Point3d.Origin, new Point3d(2, 3, 4)), captured[0].Bounds);
        var top = SettingsFor(ViewRequest.Parse("Top"), "depth=2 mm\nfarclip=noline");
        var front = SettingsFor(ViewRequest.Parse("Front"), "depth=2 mm\nfarclip=noline");
        for (var i = 0; i < 3; i++)
        {
            Assert.NotNull(ViewPreview.For(top, scene.Value));
            Assert.NotNull(ViewPreview.For(front, shared.Value));
            Assert.Same(captured, scene.Value.FrameBounds);
            Assert.Same(captured, shared.Value.FrameBounds);
        }
        Assert.Equal(0, scene.Value.PreparationCount);
    });
}
