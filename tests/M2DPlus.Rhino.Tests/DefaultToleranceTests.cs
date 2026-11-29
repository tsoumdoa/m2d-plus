using M2DPlus.Core;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.Geometry;
using Xunit;
using Xunit.Abstractions;

namespace M2DPlus.Rhino.Tests;

[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class DefaultToleranceTests(RhinoHost host, ITestOutputHelper output)
{
    private static ViewRequest View(PreparedScene scene, object source, string text = "")
    {
        var view = ViewRequest.Parse(source);
        return view with { Settings = Settings.Resolve([new("v", view.Name, view.Kind, view.Cut is not null,
            scene.Bounds.Diagonal.Length, scene.Tolerance, view.Cut?.SourceDepth)],
            [["beyond=off\nfarclip=none\n" + text]], DocumentUnits.Millimetres).Views[0] };
    }

    [RhinoFact]
    public void DefaultInvalidatesOldDocumentProjectionAndSectionsAndWorkerUseEffectiveTolerance() => host.Run(() =>
    {
        using var doc = RhinoDoc.CreateHeadless(null);
        doc.ModelUnitSystem = UnitSystem.Millimeters; doc.ModelAbsoluteTolerance = .001;
        using var box = new BoundingBox(Point3d.Origin, new Point3d(100, 100, 100)).ToBrep();
        doc.Objects.AddBrep(box);
        using var sceneCache = new SceneCache(); using var drawings = new DrawingCache();
        using var scene = BaselineTests.Capture(doc, sceneCache);
        var oldView = View(scene.Value, "Top", "tolerance=document");
        var newView = View(scene.Value, "Top");
        var identity = new RequestIdentity("same-scene", "same-view", "same-settings", 1);
        using var old = drawings.SolveAsync(BaselineTests.Capture(doc, sceneCache), identity, [oldView], new(), [], default).GetAwaiter().GetResult();
        var before = NativeDrawing.HldCalls;
        using var current = drawings.SolveAsync(BaselineTests.Capture(doc, sceneCache), identity, [newView], new(), [], default).GetAwaiter().GetResult();
        Assert.Equal(before + 1, NativeDrawing.HldCalls);
        Assert.Equal(.001, old.Views[0].Tolerance); Assert.Equal(.1, current.Views[0].Tolerance);
        Assert.DoesNotContain(current.Views[0].Diagnostics, d => d.Contains("unreasonably", StringComparison.Ordinal));
        using var reused = drawings.SolveAsync(BaselineTests.Capture(doc, sceneCache), identity, [View(scene.Value, "Top", "tolerance=.1 mm")], new(), [], default).GetAwaiter().GetResult();
        Assert.Equal(before + 1, NativeDrawing.HldCalls);

        var cut = View(scene.Value, new Plane(new Point3d(0, 0, 50), Vector3d.ZAxis));
        var request = WorkerCodec.Request.FromSettings(identity, 0, cut, new());
        var transported = WorkerCodec.Decode<WorkerCodec.Request>(WorkerCodec.Encode(request));
        Assert.Equal(.1, transported.View.Settings!.Tolerance);
        Assert.Equal("default", transported.View.Settings["tolerance"].Text);
        using var section = NativeDrawing.SolveBorrowedAsync(scene.Value, identity, [transported.View], new(), default, null).GetAwaiter().GetResult();
        var drawing = Assert.Single(section.Views);
        Assert.Null(drawing.Error); Assert.Equal(.1, drawing.Tolerance);
        Assert.Equal(10000, Assert.Single(drawing.Regions).Region.Area, 5);
        Assert.Equal(.001, doc.ModelAbsoluteTolerance);
    });

    [RhinoFact]
    public void SmallRasterModelDisclosesCoarserPixelUnderNewDefaultWithoutHld() => host.Run(() =>
    {
        using var doc = RhinoDoc.CreateHeadless(null);
        doc.ModelUnitSystem = UnitSystem.Millimeters; doc.ModelAbsoluteTolerance = .001;
        using var box = new BoundingBox(Point3d.Origin, new Point3d(100, 100, 100)).ToBrep();
        using var cache = new SceneCache();
        using var scene = BaselineTests.Capture(doc, cache, [new(box, [], "100mm-box")]);
        var before = NativeDrawing.HldCalls;
        using var old = Solve("visibility=raster\ntolerance=document");
        using var current = Solve("visibility=raster");
        var a = old.Views[0]; var b = current.Views[0];
        Assert.True(a.RasterRan, a.Info); Assert.True(b.RasterRan, b.Info);
        Assert.Equal(before, NativeDrawing.HldCalls);
        Assert.Equal(.001, a.Tolerance); Assert.Equal(.1, b.Tolerance);
        Assert.NotEmpty(a.Items); Assert.NotEmpty(b.Items);
        Assert.InRange(a.RasterPixel, .038, .039); Assert.InRange(b.RasterPixel, 1.61, 1.62);
        Assert.Contains("pixel", b.EngineSummary);
        output.WriteLine($"100 mm cube Top: document 0.001 mm pixel={a.RasterPixel:R} mm; default 0.1 mm pixel={b.RasterPixel:R} mm; HLD calls={NativeDrawing.HldCalls - before}.");

        DrawingBatch Solve(string text) => NativeDrawing.SolveBorrowedAsync(scene.Value, new("s", "v", text, 1),
            [View(scene.Value, "Top", text)], new() { Scheduler = new(6 * WorkerMemoryPolicy.GiB) }, default, null).GetAwaiter().GetResult();
    });
}
