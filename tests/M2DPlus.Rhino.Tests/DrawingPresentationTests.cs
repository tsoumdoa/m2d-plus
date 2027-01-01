using M2DPlus.Core;
using M2DPlus.Core.Output;
using M2DPlus.Core.Sections;
using M2DPlus.Rhino.Sections;
using M2DPlus.Rhino.Services;
using Rhino.Geometry;
using Xunit;
using Point = Rhino.Geometry.Point;

namespace M2DPlus.Rhino.Tests;

/// <summary>From the solved lines and regions of a view to the drawing that is shown. Several threads work on it, so everything runs more than once.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class DrawingPresentationTests(RhinoHost host)
{
    private static DrawingPiece Piece(GeometryBase geometry, string source, int[] path, LineClass kind, GeometryBase? depth = null) => new(geometry, new(source, path, geometry), kind, depth);
    private static ViewRequest View(params string[] lines)
    {
        var settings = Settings.Resolve([new("view", "view", ViewSourceKind.Plane, false, 100, .001)], [lines], DocumentUnits.Millimetres);
        Assert.False(settings.HasErrors, string.Join(";", settings.Diagnostics));
        return ViewRequest.Parse(Plane.WorldXY) with { Settings = settings.Views[0] };
    }
    private static ViewDrawing Drawing() => new() { Frame = new(Plane.WorldXY, new Interval(-50, 50), new Interval(-50, 50)), Tolerance = .001 };

    [RhinoFact] public void PiecesTakeTheOrderOfTheirPathSourceAndContentFromAnyOrder() => host.Run(() =>
    {
        // Both diagonals of a square have the same bounds, and so has each of them drawn the other way.
        var random = new Random(1); List<DrawingPiece> pieces = [];
        for (var i = 0; i < 3000; i++)
        {
            double x = random.Next(4), y = random.Next(4); var rising = random.Next(2);
            Point3d a = new(x, y + rising, 0), b = new(x + 1, y + 1 - rising, 0); if (random.Next(2) == 0) (a, b) = (b, a);
            pieces.Add(Piece(new LineCurve(a, b), "source " + random.Next(3), random.Next(3) == 0 ? [1] : [1, random.Next(12)], random.Next(2) == 0 ? LineClass.Visible : LineClass.Hidden));
        }
        static string Text(DrawingPiece p) => $"{string.Join(';', p.SourcePath)} {p.SourceIdentity} {p.GeometricKey} {p.Class}";
        var expected = pieces.OrderBy(p => p.SourcePath, OutputTree.PathOrder).ThenBy(p => p.SourceIdentity, StringComparer.Ordinal)
            .ThenBy(p => p.GeometricKey, StringComparer.Ordinal).ThenBy(p => p.Class).Select(Text).ToArray();
        for (var round = 0; round < 4; round++)
        {
            var mixed = pieces.OrderBy(_ => random.Next()).ToList(); DrawingPiece.Sort(mixed);
            Assert.Equal(expected, mixed.Select(Text));
        }
        foreach (var piece in pieces) piece.Dispose();
    });

    [RhinoFact] public void APlacedDrawingRepeatsOwnsItsCurvesAndLeavesTheSolvedOneAsItWas() => host.Run(() =>
    {
        // Lines that sink from depth 1 to 9 pass beyond = 5 halfway; arcs at depth 3 do not reach it.
        var solved = Drawing(); const int count = 2000;
        for (var i = 0; i < count; i++)
        {
            var y = i * .01; var kind = i % 5 == 4 ? LineClass.Hidden : LineClass.Visible;
            if (i % 2 == 0) solved.Pieces.Add(Piece(new LineCurve(new Point3d(0, y, 0), new Point3d(8, y, 0)) { Domain = new(0, 1) }, "line " + i, [i], kind,
                new LineCurve(new Point3d(0, y, -1), new Point3d(8, y, -9)) { Domain = new(0, 1) }));
            else
            {
                var arc = new Arc(new Plane(new Point3d(20, y, 0), Vector3d.ZAxis), .05, Math.PI).ToNurbsCurve(); var depth = arc.DuplicateCurve(); depth.Translate(0, 0, -3);
                solved.Pieces.Add(Piece(arc, "arc " + i, [i], kind, depth));
            }
        }
        solved.Pieces.Add(Piece(new Point(new Point3d(1, 2, 0)), "point", [count], LineClass.Visible, new Point(new Point3d(1, 2, -4))));
        using var raw = new DrawingBatch(new("scene", "view", "placed", 1), [solved]);
        var before = WorkerCodec.CaptureDrawing(solved, true);
        DrawingBatch Place() => DrawingPresentation.Apply(raw, raw.Identity, [View("beyond=5", "fade=on", "min visible=1")], [new Plane(new Point3d(300, 200, 100), Vector3d.YAxis, Vector3d.ZAxis)]);
        var placed = Place(); var first = WorkerCodec.CaptureDrawing(placed.Views[0], true);
        for (var round = 0; round < 3; round++) { using var again = Place(); Assert.Equal(first, WorkerCodec.CaptureDrawing(again.Views[0], true)); }
        Assert.Equal(before, WorkerCodec.CaptureDrawing(solved, true));

        raw.Dispose(); var pieces = placed.Views[0].Items;
        Assert.Equal(pieces.Select(p => p.SourcePath[0]).Order(), pieces.Select(p => p.SourcePath[0]));
        var line = pieces.Where(p => p.SourceIdentity == "line 0").ToArray(); Assert.Equal([LineClass.Visible, LineClass.Beyond], line.Select(p => p.Class));
        Assert.Equal(new DepthInterval(1, 5), line[0].Depths); Assert.Equal(new DepthInterval(5, 9), line[1].Depths);
        Assert.Equal(new Point3d(300, 200, 100), ((Curve)line[0].Geometry).PointAtStart); Assert.Equal(new Point3d(300, 208, 100), ((Curve)line[1].Geometry).PointAtEnd);
        Assert.Single(pieces, p => p.SourceIdentity == "line 4" && p.Class == LineClass.Hidden);
        Assert.Single(pieces, p => p.SourceIdentity == "point"); Assert.All(pieces, p => Assert.True(p.Geometry.IsValid && p.DepthGeometry!.IsValid));
        placed.Dispose();
    });

    [RhinoFact] public void TheFirstPieceThatFailsIsTheOneReported() => host.Run(() =>
    {
        for (var round = 0; round < 20; round++)
            Assert.Equal("piece 699", Assert.Throws<InvalidOperationException>(() =>
                DrawingPresentation.Each(5000, i => { if (i % 700 == 699) throw new InvalidOperationException($"piece {i}"); })).Message);
    });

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
