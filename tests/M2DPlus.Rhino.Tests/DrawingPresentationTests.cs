using M2DPlus.Core;
using M2DPlus.Core.Sections;
using M2DPlus.Rhino.Sections;
using M2DPlus.Rhino.Services;
using Rhino.Geometry;
using Xunit;

namespace M2DPlus.Rhino.Tests;

/// <summary>From the solved regions of a view to the drawing that is shown.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class DrawingPresentationTests(RhinoHost host)
{
    private static ViewRequest View(params string[] lines)
    {
        var settings = Settings.Resolve([new("view", "view", ViewSourceKind.Plane, false, 100, .001)], [lines], DocumentUnits.Millimetres);
        Assert.False(settings.HasErrors, string.Join(";", settings.Diagnostics));
        return ViewRequest.Parse(Plane.WorldXY) with { Settings = settings.Views[0] };
    }
    private static ViewDrawing Drawing() => new() { Frame = new(Plane.WorldXY, new Interval(-50, 50), new Interval(-50, 50)), Tolerance = .001 };

    [RhinoFact] public void ARegionThatIsNotMergedKeepsTheLoopsEdgesAndAreaItWasCutWith() => host.Run(() =>
    {
        // Two squares side by side. Their cut edges are not the sides of their loops, and their areas carry what the cut made of them.
        static SectionRegion Square(string id, double x, double area)
        {
            var loop = new Rectangle3d(Plane.WorldXY, new Interval(x, x + 4), new Interval(-2, 2)).ToNurbsCurve(); loop.Domain = new(0, 16);
            return new(id, [new(loop, false, [new(loop.Trim(new Interval(0, 6)), EdgeOrigin.PhysicalCut), new(loop.Trim(new Interval(6, 16)), EdgeOrigin.Crop)])], null, [id],
                SectionStyleSnapshot.Default(), SectionStatus.Crossing, area, null);
        }
        var solved = Drawing(); solved.Regions.Add(new(Square("left", -4, 16.0000001), [0])); solved.Regions.Add(new(Square("right", 0, 15.9999999), [1]));
        using var raw = new DrawingBatch(new("scene", "view", "regions", 1), [solved]); var before = WorkerCodec.CaptureDrawing(solved, true);
        static string[] Cut(ViewDrawing view) => [.. view.Regions.Select(r => r.Region).Select(r => $"{r.Area:R} " + string.Join(' ', r.Loops.Select(l =>
            GeometryFingerprint.Compute(l.Curve) + string.Join(' ', l.Edges.Select(e => e.Origin + GeometryFingerprint.Compute(e.Curve))))))];
        using (var separate = DrawingPresentation.Apply(raw, raw.Identity, [View("cuts=separate")], []))
        {
            Assert.Equal(Cut(solved), Cut(separate.Views[0])); Assert.All(separate.Views[0].Regions, r => Assert.NotNull(r.Region.Hatch));
        }
        using (var merged = DrawingPresentation.Apply(raw, raw.Identity, [View("cuts=merge")], []))
        {
            var one = Assert.Single(merged.Views[0].Regions).Region; Assert.Equal(["left", "right"], one.SourceIds); Assert.Equal(32, one.Area, 6);
        }
        Assert.Equal(before, WorkerCodec.CaptureDrawing(solved, true));
    });
}
