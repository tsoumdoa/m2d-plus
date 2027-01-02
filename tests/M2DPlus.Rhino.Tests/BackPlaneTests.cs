using M2DPlus.Core;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.Geometry;
using Xunit;

namespace M2DPlus.Rhino.Tests;

/// <summary>Bodies the back plane cuts. The line the plane makes is left out or named Far clip; a line of the body in front of it
/// stays, also where both look the same from the view.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class BackPlaneTests(RhinoHost host)
{
    // Each looks along its -Z, is cut 1000 in front of the origin and has its back plane 100 behind it.
    private static Plane Down => Plane.WorldXY;
    private static Plane Up => new(Point3d.Origin, Vector3d.XAxis, -Vector3d.YAxis);
    private static Plane North => new(Point3d.Origin, Vector3d.XAxis, Vector3d.ZAxis);

    private static void Draw(Brep body, Plane look, string engine, string farClip, Action<ViewDrawing> check)
    {
        using var doc = RhinoDoc.CreateHeadless(null); doc.ModelUnitSystem = UnitSystem.Millimeters; doc.ModelAbsoluteTolerance = .001;
        using var cache = new SceneCache(); using var lease = BaselineTests.Capture(doc, cache, [new(body, [], "body")]); var scene = lease.Value;
        var view = ViewRequest.Parse(new Box(look, new Interval(-3000, 3000), new Interval(-3000, 3000), new Interval(-100, 1000)));
        view = view with { Settings = Settings.Resolve([new("back-plane", view.Name, view.Kind, true, scene.Bounds.Diagonal.Length, scene.Tolerance, view.Cut!.SourceDepth)],
            [[$"visibility={engine}\nhidden=on\nbeyond=off\nfarclip={farClip}"]], DocumentUnits.Millimetres).Views[0] };
        using var batch = NativeDrawing.SolveBorrowedAsync(scene, new(scene.Revision, "back-plane", "settings", 1), [view],
            new() { IsWorker = true, Scheduler = new(6 * WorkerMemoryPolicy.GiB) }, default, null).GetAwaiter().GetResult();
        var drawing = Assert.Single(batch.Views); Assert.Null(drawing.Error); Assert.False(drawing.Report.Quarantined, drawing.Info);
        Assert.Equal(engine == "m2d", drawing.IntervalRan); Assert.Equal(engine == "hld" ? 1 : 0, drawing.NativeCalls);
        check(drawing);
    }

    /// <summary>The lines drawn, where they are in space. Our own engine may return an edge that is also an outline twice, Rhino's draws each once.</summary>
    private static string[] Lines(ViewDrawing drawing)
    {
        var all = drawing.Items.Select(p => { var line = Assert.IsAssignableFrom<Curve>(p.DepthGeometry); return Line(p.Class, line.PointAtStart, line.PointAtEnd); }).Order().ToArray();
        return drawing.IntervalRan ? all.Distinct().ToArray() : all;
    }
    private static string Line(LineClass kind, Point3d a, Point3d b) => kind + " " + string.Join(" to ", new[] { a, b }
        .Select(p => (X: (int)Math.Round(p.X), Y: (int)Math.Round(p.Y), Z: (int)Math.Round(p.Z))).Order().Select(p => $"{p.X},{p.Y},{p.Z}"));
    private static IEnumerable<string> Ring(LineClass kind, params Point3d[] corners) => corners.Select((p, i) => Line(kind, p, corners[(i + 1) % corners.Length]));
    private static Brep Box(double x0, double y0, double z0, double x1, double y1, double z1) => Brep.CreateFromBox(new BoundingBox(new Point3d(x0, y0, z0), new Point3d(x1, y1, z1)));

    [RhinoTheory]
    [InlineData("hld", "noline")]
    [InlineData("hld", "line")]
    [InlineData("m2d", "noline")]
    [InlineData("m2d", "line")]
    public void ABodyRunningStraightBackKeepsItsOutline(string engine, string farClip) => host.Run(() =>
    {
        using var ground = Box(0, 0, -240, 1000, 600, 0);
        Draw(ground, Down, engine, farClip, d => Assert.Equal(Ring(LineClass.Visible, new(0, 0, 0), new(1000, 0, 0), new(1000, 600, 0), new(0, 600, 0)).Order(), Lines(d)));
        using var ceiling = Box(0, 0, 0, 1000, 600, 240);
        Draw(ceiling, Up, engine, farClip, d => Assert.Equal(Ring(LineClass.Visible, new(0, 0, 0), new(1000, 0, 0), new(1000, 600, 0), new(0, 600, 0)).Order(), Lines(d)));
        using var wall = Box(0, 20, 0, 200, 4000, 2400);
        Draw(wall, North, engine, farClip, d => Assert.Equal(Ring(LineClass.Visible, new(0, 20, 0), new(200, 20, 0), new(200, 20, 2400), new(0, 20, 2400)).Order(), Lines(d)));
        using var column = new Cylinder(new Circle(new Plane(new Point3d(0, 0, -240), Vector3d.ZAxis), 200), 240).ToBrep(true, true);
        Draw(column, Down, engine, farClip, d =>
        {
            Assert.NotEmpty(d.Items);
            Assert.All(d.Items, p => { Assert.Equal(LineClass.Visible, p.Class); Assert.Equal(0, p.DepthGeometry!.GetBoundingBox(true).Min.Z, 3); });
        });
        // Cut in front as well, the same outline is the cut's.
        using var tower = Box(0, 0, -240, 1000, 600, 1200);
        Draw(tower, Down, engine, farClip, d => { Assert.Empty(d.Items); Assert.Single(d.Regions); });
    });

    [RhinoTheory]
    [InlineData("hld", "noline")]
    [InlineData("hld", "line")]
    [InlineData("m2d", "noline")]
    [InlineData("m2d", "line")]
    public void AnEdgeThatStartsInTheBackPlaneAndLeavesItStays(string engine, string farClip) => host.Run(() =>
    {
        // The roof rises from the back plane at x = 0. Its two sloping edges lie on upright faces, right in front of the plane's own lines.
        using var shed = Brep.CreateFromBox([new(0, 0, -240), new(1000, 0, -240), new(1000, 600, -240), new(0, 600, -240),
            new(0, 0, -100), new(1000, 0, 200), new(1000, 600, 200), new(0, 600, -100)]);
        Draw(shed, Down, engine, farClip, d => Assert.Equal(Ring(LineClass.Visible, new(0, 0, -100), new(1000, 0, 200), new(1000, 600, 200), new(0, 600, -100)).Order(), Lines(d)));
    });

    [RhinoTheory]
    [InlineData("hld", "none")]
    [InlineData("hld", "noline")]
    [InlineData("hld", "line")]
    [InlineData("m2d", "none")]
    [InlineData("m2d", "noline")]
    [InlineData("m2d", "line")]
    public void AnUprightSheetThroughBothPlanesIsOneCutLine(string engine, string farClip) => host.Run(() =>
    {
        using var surface = new PlaneSurface(new Plane(Point3d.Origin, Vector3d.XAxis, Vector3d.ZAxis), new Interval(0, 1000), new Interval(-240, 1200)); using var sheet = surface.ToBrep();
        Draw(sheet, Down, engine, farClip, d =>
        {
            Assert.Empty(d.Items); var region = Assert.Single(d.Regions).Region; Assert.Null(region.Hatch);
            var line = Assert.Single(region.Loops).Curve; Assert.Equal(Line(LineClass.Cut, new(0, 0, 1000), new(1000, 0, 1000)), Line(LineClass.Cut, line.PointAtStart, line.PointAtEnd));
        });
    });

    [RhinoTheory]
    [InlineData("hld")]
    [InlineData("m2d")]
    public void ALineOnlyTheBackPlaneMakesIsDrawnWhenAskedFor(string engine) => host.Run(() =>
    {
        // A square of 800 at z = -300 that narrows to 200 at z = 500: 650 wide where the back plane cuts it, with no edge of its own there.
        using var tapered = Brep.CreateFromBox([new(-400, -400, -300), new(400, -400, -300), new(400, 400, -300), new(-400, 400, -300),
            new(-100, -100, 500), new(100, -100, 500), new(100, 100, 500), new(-100, 100, 500)]);
        string[] own = [];
        Draw(tapered, Down, engine, "noline", d => own = Lines(d));
        Assert.Equal(8, own.Length); Assert.All(own, l => Assert.StartsWith("Visible ", l));
        Draw(tapered, Down, engine, "line", d => Assert.Equal(own.Concat(Ring(LineClass.FarClip, new(-325, -325, -100), new(325, -325, -100), new(325, 325, -100), new(-325, 325, -100))).Order(), Lines(d)));
    });
}
