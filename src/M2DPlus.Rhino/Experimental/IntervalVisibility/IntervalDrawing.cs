using System.Diagnostics;
using M2DPlus.Core;
using M2DPlus.Core.Experimental;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Core.Experimental.SurfaceMeshing;
using M2DPlus.Core.Sections;
using M2DPlus.Rhino.Experimental.Shared;
using M2DPlus.Rhino.Sections;
using M2DPlus.Rhino.Services;
using Rhino.Geometry;
using Point = Rhino.Geometry.Point;

namespace M2DPlus.Rhino.Experimental.IntervalVisibility;

/// <summary>
/// Draws one view with M2D+: what the plane cuts, and the lines beyond it. Plans, sections, elevations and 3D views all take this one path. It
/// reads the objects where they are kept, and takes what did not change since the last drawing of the view from <see cref="KeptDrawings"/>.
/// </summary>
internal sealed class IntervalDrawing
{
    // Phase names, also read by the bench.
    private const string Reading = IntervalPolicy.Label + " reading", Meshing = IntervalPolicy.Label + " meshing", Lines = IntervalPolicy.Label + " classification";

    /// <param name="Clear">Glass that is seen through.</param>
    /// <param name="Whole">The clipping plane leaves it alone.</param>
    private readonly record struct Source(SceneLeaf Leaf, Affine Form, Affine Place, bool Clear, bool Whole);

    private readonly PreparedScene _scene;
    private readonly ViewRequest _view;
    private readonly NativeSettings _settings;
    private readonly ViewRange _range;
    private readonly ViewDrawing _output;
    private readonly ParallelOptions _options;
    private readonly Source[] _sources;
    private readonly double _finest;
    private DrawnView _drawn;
    /// <summary>What the plane leaves alone and stands in front of it, or a part of it.</summary>
    private Extent[] _inFront = [];

    internal static bool IsFor(ViewRequest view) => view.Settings?.Visibility == VisibilityMode.Interval;

    /// <summary>Null when Rhino HLD has to draw the whole view.</summary>
    /// <param name="failure">Why this engine could not. Null when it was not asked for.</param>
    internal static ViewDrawing? Solve(PreparedScene scene, ViewRequest view, NativeSettings settings, CancellationToken token, out Exception? failure)
    {
        failure = null; if (!IsFor(view)) return null;
        if (view.Error is not null) return new() { Name = view.Name, Settings = view.Settings, Tolerance = view.Settings!.Tolerance, Error = view.Error, Reuse = DrawingReuse.Reusable };
        var timer = Stopwatch.StartNew(); var drawing = new IntervalDrawing(scene, view, settings, token); var output = drawing._output;
        try
        {
            drawing.Draw(); output.Seconds = timer.Elapsed.TotalSeconds; return output;
        }
        catch (Exception error) when (ProjectionRoute.Handles(error, settings)) { failure = error; }
        catch { output.Dispose(); throw; }
        output.Dispose(); token.ThrowIfCancellationRequested(); return null;
    }

    private IntervalDrawing(PreparedScene scene, ViewRequest view, NativeSettings settings, CancellationToken token)
    {
        var tolerance = view.Settings!.Tolerance;
        // An automatic depth ends behind everything. It follows the model, and the kept drawing need not.
        var ends = view.Cut?.SourceDepth is not null || view.Settings.DepthIsChosen;
        view = ViewSourceCull.ResolveView(view, scene.Bounds, tolerance);
        _scene = scene; _view = view; _settings = settings; _range = new(view.Settings!); _finest = IntervalPolicy.MeshTolerance(tolerance, scene.MillimetresPerUnit);
        var threads = settings.MultipleThreads ? Math.Min(16, Environment.ProcessorCount) : 1; _options = new() { MaxDegreeOfParallelism = threads, CancellationToken = token };
        var frame = view.Cut is null ? view.Resolve(scene.Bounds, tolerance) : DrawingFrames.Resolve(view, scene.FrameBounds, scene.Bounds, tolerance);
        _output = new() { Name = view.Name, Settings = view.Settings, Tolerance = tolerance, Frame = frame, Reuse = DrawingReuse.Reusable, MultipleThreads = threads > 1, Realization = settings.IsWorker ? "isolated worker" : "host process" };

        Vector3d x = frame.Plane.XAxis, y = frame.Plane.YAxis, z = frame.Plane.ZAxis;
        var cut = view.Cut is { } plane ? Along(z, plane.Plane.Origin) : double.PositiveInfinity;
        var far = _range.ClipsFar && ends ? (view.Cut is null ? Along(z, frame.Plane.Origin) : cut) - _range.Depth : double.NegativeInfinity;
        double x0 = double.NegativeInfinity, y0 = x0, x1 = double.PositiveInfinity, y1 = x1;
        if (view.Cut?.Crop is not null || view.Named is { Crop: true })
        {
            // The plane of a named view is moved in front of the model. What it shows stays.
            var origin = view.Named?.Camera.Origin ?? frame.Plane.Origin; double u = Along(x, origin), v = Along(y, origin);
            (x0, x1, y0, y1) = (u + frame.X.Min, u + frame.X.Max, v + frame.Y.Min, v + frame.Y.Max);
        }
        _drawn = new(new(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0), cut, far, x0, y0, x1, y1, tolerance, _finest, 0,
            view.Settings!.Hidden, view.Settings.Tangents, view.Settings.Seams, view.Settings.CutOnly || view.Cut is not null && _range.Regime != DepthRegime.Volume, _range.GenerateFarClipLines);

        var sources = new List<Source>(); var uncut = _drawn.Uncut();
        foreach (var leaf in scene.TransportLeaves)
        {
            var (form, place) = ShapeReader.Split(PreparedScene.Combined(leaf.Chain)); var box = leaf.Geometry.Value.Enclosure; var whole = view.Cut?.Participates(leaf.Section) == false;
            if (!box.IsValid || (whole ? uncut : _drawn).Reaches(place.After(form), (box.Min.X, box.Min.Y, box.Min.Z), (box.Max.X, box.Max.Y, box.Max.Z), out var top) && (!_drawn.CutOnly || top > cut + tolerance))
                sources.Add(new(leaf, form, place, view.Settings.Glass == GlassMode.Clear && leaf.Section.Transparent, whole));
        }
        sources.Sort((a, b) => NativeDrawing.CompareSources(a.Leaf.Path, a.Leaf.Identity, b.Leaf.Path, b.Leaf.Identity)); _sources = [.. sources];
    }

    private static double Along(Vector3d axis, Point3d p) => axis.X * p.X + axis.Y * p.Y + axis.Z * p.Z;

    private void Draw()
    {
        using var phase = _output.Phases.Start(Reading); var token = _options.CancellationToken; var millimetres = _scene.MillimetresPerUnit; var notes = _output._diagnostics;
        if (!(millimetres > 0) || !double.IsFinite(millimetres)) throw new ProjectionSourceRefusal("document unit scale unavailable");
        var budget = ProjectionRoute.Budget(_scene, _settings, IntervalPolicy.Label); _settings.MeshEngineStarting?.Invoke();
        var ((kept, known), coarser) = _settings.InsideRhino is null ? IntervalPolicy.WithinMemory(_finest, millimetres, With) : (With(_finest), false);
        (KeptDrawing, ShapeReader.Known[]) With(double mesh)
        {
            token.ThrowIfCancellationRequested(); phase.Next(Reading); var store = _scene.KeptDrawings; long triangles = 0;
            var keys = Array.ConvertAll(_sources, s => new ShapeReader.Key(s.Leaf.Key, s.Form, mesh, _scene.AngleTolerance));
            var shapes = new Dictionary<ShapeReader.Key, ShapeReader.Known>(); var missing = new Dictionary<ShapeReader.Key, SceneLeaf>();
            for (var i = 0; i < keys.Length; i++)
                if (!shapes.ContainsKey(keys[i]) && !missing.ContainsKey(keys[i])) { if (store?.Shape(keys[i]) is { } shape) shapes.Add(keys[i], shape); else missing.Add(keys[i], _sources[i].Leaf); }
            void Fits(long count) { if (count > budget / BytesPerTriangle) throw new MemoryRefusal(IntervalPolicy.Label + " memory admission: tessellation exceeds projection budget"); }
            Fits(store?.Triangles(missing.Keys) ?? 0);
            var bodies = ShapeReader.Read([.. missing.Select(m => (m.Key, m.Value))], token);
            phase.Next(Meshing);
            var made = ShapeReader.Mesh(bodies, mesh, _scene.AngleTolerance, _options, (key, count) => { store?.Count(key, count); Fits(Interlocked.Add(ref triangles, count)); });
            for (var i = 0; i < made.Length; i++) shapes.Add(bodies[i].Key, made[i]);
            phase.Next(Lines);
            _drawn = _drawn with { Mesh = mesh, FreeCurve = IntervalPolicy.FreeCurveError(_finest, mesh) };
            var drawing = KeptDrawing.Draw([.. _sources.Select((s, i) => new PlacedShape(shapes[keys[i]].Shape, s.Place, s.Clear, s.Whole))], _drawn, store?.Before(_settings.Component, _drawn), _options.MaxDegreeOfParallelism, budget - triangles * BytesPerTriangle, token);
            store?.Keep(_settings.Component, drawing, shapes);
            return (drawing, [.. shapes.Values]);
        }

        phase.Next("output construction");
        notes.Add($"Admission: {_scene.Cost.GeometryBytes} geometry bytes; {_scene.Cost.BrepFaces} faces; {_scene.Cost.MeshTriangles} triangles; {_scene.SourceCount} sources.");
        notes.Add($"culled {_scene.SourceCount - _sources.Length} sources outside the view");
        notes.Add(FormattableString.Invariant($"{IntervalPolicy.Label} engine: experimental; what is hidden is found with flat facets within about {_drawn.Mesh * millimetres:G3} mm of curved faces; small gaps, contacts and grazing faces may differ from HLD; visibility and cuts not certified. Policy={IntervalPolicy.Identity}."));
        if (coarser)
        {
            // The view's key holds the scene's cost, and with it the full reservation. It does not know that less was free.
            if (budget < RasterPolicy.ProjectionEstimate(_scene.Cost)) _output.Reuse = DrawingReuse.NonReusable;
            notes.Add($"{IntervalPolicy.Label} engine: a finer mesh did not fit the memory reserved for this view, so curved faces are coarser than usual.");
        }
        if (known.Count(k => !k.Valid) is > 0 and var invalid) notes.Add($"{IntervalPolicy.Label} engine: {invalid} objects fail Rhino validity checks; what is drawn of them is approximate, not certified.");
        if (known.Count(k => k.ByRhino && k.Shape.Faces.Length > 0) is > 0 and var byRhino) notes.Add($"{IntervalPolicy.Label} meshing: Rhino's mesher did {byRhino} of {known.Count(k => k.Shape.Faces.Length > 0 && !k.Shape.IsMesh)} solids and surfaces.");
        notes.Add($"{IntervalPolicy.Label} threading: reading=serial; the rest={(_output.MultipleThreads ? "parallel" : "serial")}; may use {budget} bytes.");
        notes.Add(FormattableString.Invariant($"{IntervalPolicy.Label}: objects={_sources.Length}; changed={kept.Changed}; looked at {kept.Triangles} triangles and {kept.Lines} lines; mesh tolerance={_drawn.Mesh:G6} document units."));
        if (_view.Cut is not null && _range.Regime != DepthRegime.Volume && !_view.Settings!.CutOnly) notes.Add(_range.Regime == DepthRegime.SectionOnly ? ViewNotices.ZeroDepth : ViewNotices.ThinDepth);

        _inFront = [.. kept.Objects.Where(o => o is { InView: not null, Placed: { Whole: true, Clear: false }, Shape.Faces.Length: > 0 } && Top(o) > _drawn.Cut + _drawn.Tolerance).Select(o => o.InView!.Extent.Grown(_drawn.Tolerance))];
        var parts = new Part[_sources.Length]; for (var i = 0; i < parts.Length; i++) parts[i] = new(this, _sources[i], kept.Objects[i]);
        try { Parallel.ForEach(parts, _options, p => p.Make()); } catch { foreach (var part in parts) part.Dispose(); throw; }
        foreach (var part in parts) { _output.Pieces.AddRange(part.Pieces); _output.Regions.AddRange(part.Regions); _output.OverlapOnlyRegions.AddRange(part.Covered); _output.HiddenPoints += part.Hidden; }
        if (_view.Settings!.CutOnly && _output.Regions.Count + _output.Pieces.Count == 0) notes.Add(ViewNotices.CutOnlyEmpty);
        if (_output.OverlapOnlyRegions.Count > 0) notes.Add($"{_output.OverlapOnlyRegions.Count} cuts lie behind something that the clipping plane leaves alone: region/Hatch withheld, outline Unresolved.");

        phase.Next("tolerance census");
        var seen = kept.Objects.Select(o => o.InView).OfType<ShapeInView>().ToArray(); _output.SubToleranceSourceEdges = seen.Sum(s => s.ShortEdges);
        _output.SubToleranceBoundsGaps = ToleranceDiagnostics.CloseGaps(seen.Select(s => new BoundingBox(s.Extent.X0, s.Extent.Y0, 0, s.Extent.X1, s.Extent.Y1, 0)), 2 * _output.Tolerance, token);
        notes.Add($"Compute: {HldProjection.Policy}; fingerprint={WorkerCodec.Fingerprint()}; processors={Environment.ProcessorCount}.");
        _output.Report = new(IntervalPolicy.Name, _output.Pieces.Count(p => p.Class == LineClass.Unresolved), 0, _scene.Unsupported, _scene.Conversions, false)
        { ValidationDomain = IntervalPolicy.Label + " cuts and visibility, curved faces approximated; not certified" };
    }

    /// <summary>How high an object reaches in the view.</summary>
    private double Top(KeptDrawing.Item item)
    {
        var to = _drawn.Turn.After(item.Place); var p = item.Shape.Points; var top = double.MinValue;
        for (var i = 0; i < p.Length; i += 3) top = Math.Max(top, to.Zx * p[i] + to.Zy * p[i + 1] + to.Zz * p[i + 2] + to.Z);
        return top;
    }

    /// <summary>A triangle in a shape, with its share of the corners and of the working memory of the mesher.</summary>
    private const long BytesPerTriangle = 200;

    /// <summary>What is drawn of one object, as Rhino's curves.</summary>
    private sealed class Part(IntervalDrawing view, Source source, KeptDrawing.Item item) : IDisposable
    {
        internal readonly List<DrawingPiece> Pieces = []; internal readonly List<DrawingRegion> Regions = [], Covered = [];
        /// <summary>Points that something hides.</summary>
        internal int Hidden { get; private set; }
        private readonly double _tolerance = view._output.Tolerance;
        private readonly Affine _turn = view._drawn.Turn;
        /// <summary>The height of the plane that is drawn on.</summary>
        private readonly double _paper = Along(view._output.Frame.Plane.ZAxis, view._output.Frame.Plane.Origin);
        /// <summary>The curve that the last piece was a part of, in space and on the plane. The circle when it is one in the drawing too.</summary>
        private (CurveData Curve, NurbsCurve Space, NurbsCurve Flat, Arc? Ring)? _bent;

        internal void Make()
        {
            if (item.InView is not { } seen) return;
            for (var s = 0; s < item.Drawn.Length; s++)
            {
                var stroke = seen.Strokes[s]; var p = stroke.Points;
                if (stroke.Role != StrokeRole.Point) foreach (var stretch in item.Drawn[s]) Draw(stroke, stretch);
                else if (Array.Exists(item.Drawn[s], d => d.Visible)) Add(new Point(World(p[0], p[1], _paper)), new Point(World(p[0], p[1], p[2])), LineClass.Visible, false);
                else Hidden++;
            }
            Drop();
            for (var n = 0; n < seen.Regions.Length; n++) Cut(seen.Regions[n], n);
        }

        public void Dispose()
        {
            foreach (var piece in Pieces) piece.Dispose(); foreach (var region in Regions.Concat(Covered)) region.Region.Dispose(); Pieces.Clear(); Regions.Clear(); Covered.Clear(); Drop();
        }

        private void Drop() { _bent?.Space.Dispose(); _bent?.Flat.Dispose(); _bent = null; }

        private Point3d World(double x, double y, double z) => new(_turn.Xx * x + _turn.Yx * y + _turn.Zx * z, _turn.Xy * x + _turn.Yy * y + _turn.Zy * z, _turn.Xz * x + _turn.Yz * y + _turn.Zz * z);

        private void Draw(Stroke stroke, in Stretch stretch)
        {
            // What is left of a line beside another one may be no more than the error of both.
            var p = stroke.Part(stretch.From, stretch.To, out var at); if (Stroke.IsPlace(p, stretch is { From: <= 0, To: >= 1 } ? _tolerance : _tolerance + view._drawn.Mesh)) return;
            Curve drawn, space;
            if (IsStraight(stroke.Curve, at, ref p))
            {
                // Both with the same parameters, so that a place on one is found on the other.
                var length = new Vector3d(p[^3] - p[0], p[^2] - p[1], 0).Length; drawn = new LineCurve(new Line(World(p[0], p[1], _paper), World(p[^3], p[^2], _paper)), 0, length); space = Over(p, length);
            }
            else if (stroke.Curve is not { } curve || !Trimmed(curve, at![0], at[^1], out drawn, out space))
            {
                var on = new Point3d[p.Length / 3]; var above = new Point3d[on.Length];
                for (var i = 0; i < on.Length; i++) { on[i] = World(p[3 * i], p[3 * i + 1], _paper); above[i] = World(p[3 * i], p[3 * i + 1], p[3 * i + 2]); }
                drawn = new PolylineCurve(on); space = new PolylineCurve(above);
            }
            Add(drawn, space, !stretch.Visible ? LineClass.Hidden : stroke.Role == StrokeRole.End ? LineClass.FarClip : LineClass.Visible, stroke.Role is StrokeRole.Outline or StrokeRole.Fold);
        }

        /// <summary>Whether a line is straight in the drawing. If so, and it follows a curve, it gets more points on that.</summary>
        private bool IsStraight(CurveData? curve, double[]? at, ref double[] p)
        {
            var within = IntervalPolicy.LineTolerance(view._drawn.Mesh); if (!Stroke.IsStraight(p, within)) return false; if (curve is null) return true;
            var space = Bent(curve).Space; p = Stroke.Closer(at!, t => { var q = space.PointAt(t); return (_turn.Xx * q.X + _turn.Xy * q.Y + _turn.Xz * q.Z, _turn.Yx * q.X + _turn.Yy * q.Y + _turn.Yz * q.Z, _turn.Zx * q.X + _turn.Zy * q.Y + _turn.Zz * q.Z); });
            return Stroke.IsStraight(p, within);
        }

        private void Add(GeometryBase drawn, GeometryBase space, LineClass kind, bool profile)
        {
            try { Pieces.Add(new(drawn, new(source.Leaf.Identity, source.Leaf.Path, drawn) { Section = source.Leaf.Section, SourceItem = source.Leaf.SourceItem }, kind, space) { Profile = profile }); }
            catch { drawn.Dispose(); space.Dispose(); throw; }
        }

        /// <summary>A line that is straight in the drawing, where it is in space. Its parameters are distances in the drawing.</summary>
        private Curve Over(double[] p, double length)
        {
            if (p.Length == 6) return new LineCurve(new Line(World(p[0], p[1], p[2]), World(p[3], p[4], p[5])), 0, length);
            var points = new List<Point3d>(p.Length / 3); var at = new List<double>(p.Length / 3); double x = (p[^3] - p[0]) / length, y = (p[^2] - p[1]) / length;
            for (var i = 0; i < p.Length; i += 3)
            {
                var along = i == p.Length - 3 ? length : (p[i] - p[0]) * x + (p[i + 1] - p[1]) * y; if (i > 0 && i < p.Length - 3 && !(along > at[^1] && along < length)) continue;
                points.Add(World(p[i], p[i + 1], p[i + 2])); at.Add(along);
            }
            var curve = new NurbsCurve(3, false, 2, points.Count); for (var i = 0; i < at.Count; i++) { curve.Points.SetPoint(i, points[i]); curve.Knots[i] = at[i]; }
            return curve;
        }

        private (CurveData Curve, NurbsCurve Space, NurbsCurve Flat, Arc? Ring) Bent(CurveData curve)
        {
            if (!ReferenceEquals(_bent?.Curve, curve))
            {
                Drop(); var z = new Vector3d(_turn.Zx, _turn.Zy, _turn.Zz); const double Same = .001;
                var onto = new Affine(1 - z.X * z.X, -z.X * z.Y, -z.X * z.Z, z.X * _paper, -z.Y * z.X, 1 - z.Y * z.Y, -z.Y * z.Z, z.Y * _paper, -z.Z * z.X, -z.Z * z.Y, 1 - z.Z * z.Z, z.Z * _paper);
                var whole = Nurbs(curve, item.Place); var isRing = whole.TryGetArc(out var ring, Same / view._scene.MillimetresPerUnit) && ring.Radius * Vector3d.CrossProduct(ring.Plane.Normal, z).Length <= Same / view._scene.MillimetresPerUnit;
                _bent = (curve, whole, Nurbs(curve, onto.After(item.Place)), isRing ? ring : null);
            }
            return _bent!.Value;
        }

        /// <summary>A part of a bent curve. A circle that is one in the drawing too stays a circle.</summary>
        private bool Trimmed(CurveData curve, double from, double to, out Curve drawn, out Curve space)
        {
            var bent = Bent(curve);
            if (bent.Ring is { } circle)
            {
                // It may lean a hair from the drawing, and what is drawn does not.
                Plane From(Curve on, Point3d centre, Vector3d normal) { var start = on.PointAt(from) - centre; return new(centre, start, Vector3d.CrossProduct(normal, start)); }
                var z = new Vector3d(_turn.Zx, _turn.Zy, _turn.Zz); var plane = From(bent.Flat, circle.Center + z * (_paper - z * (Vector3d)circle.Center), circle.Plane.Normal * z > 0 ? z : -z);
                double Angle(double at) { plane.ClosestParameter(bent.Flat.PointAt(at), out var u, out var v); var found = Math.Atan2(v, u); return found < 0 ? found + 2 * Math.PI : found; }
                var angle = Angle(to); if (angle <= Angle((from + to) / 2)) angle = 2 * Math.PI; // once around, and back at the start
                drawn = new ArcCurve(new Arc(plane, circle.Radius, angle)); space = new ArcCurve(new Arc(From(bent.Space, circle.Center, circle.Plane.Normal), circle.Radius, angle));
                return true;
            }
            drawn = bent.Flat.Trim(from, to); space = bent.Space.Trim(from, to);
            if (drawn is not null && space is not null) return true;
            drawn?.Dispose(); space?.Dispose(); return false;
        }

        private static NurbsCurve Nurbs(CurveData c, in Affine a)
        {
            var p = c.Points; var rational = false; for (var i = 3; i < p.Length; i += 4) rational |= p[i] != 1;
            var curve = new NurbsCurve(3, rational, c.Degree + 1, c.Count);
            for (int i = 0, k = 0; i < c.Count; i++, k += 4)
            {
                double x = a.Xx * p[k] + a.Xy * p[k + 1] + a.Xz * p[k + 2] + a.X * p[k + 3], y = a.Yx * p[k] + a.Yy * p[k + 1] + a.Yz * p[k + 2] + a.Y * p[k + 3], z = a.Zx * p[k] + a.Zy * p[k + 1] + a.Zz * p[k + 2] + a.Z * p[k + 3];
                if (rational) curve.Points.SetPoint(i, new Point4d(x, y, z, p[k + 3])); else curve.Points.SetPoint(i, x, y, z);
            }
            for (var i = 0; i < c.Knots.Length; i++) curve.Knots[i] = c.Knots[i];
            return curve;
        }

        /// <summary>The hatch is made later, when the styles of all objects are known.</summary>
        private void Cut(CutRegion region, int number)
        {
            var leaf = source.Leaf; var line = region.Area == 0;
            var covered = IsCovered(region.Loops[0].Points); var loops = new List<SectionLoop>();
            try
            {
                foreach (var loop in region.Loops)
                {
                    loops.Add(new(Border(loop, loop.Runs), loops.Count > 0, Edges(loop)));
                    if (covered) Add(loops[^1].Curve.DuplicateCurve(), loops[^1].Curve.DuplicateCurve(), LineClass.Unresolved, false);
                }
                (covered ? Covered : Regions).Add(new(new($"{SectionPolicy.MembershipKey([leaf.Identity])}/{(line ? "outline" : "region")}/{number}", loops, null, [leaf.Identity], SectionPolicy.EffectiveStyle(view._view.Cut!.Style(leaf.Section), HatchMode.Styles),
                    line ? SectionStatus.OutlineOnly : SectionStatus.Crossing, region.Area, line ? "Open geometry has no material fill." : null), (int[])leaf.Path.Clone()) { Source = leaf.Section, SourceItem = leaf.SourceItem });
            }
            catch { foreach (var loop in loops) loop.Dispose(); throw; }
        }

        /// <summary>Whether something may stand in front of a cut that the plane leaves alone. How much of the cut it covers is not worked out.</summary>
        private bool IsCovered(double[] outline)
        {
            if (view._inFront.Length == 0) return false;
            double x0 = double.MaxValue, y0 = x0, x1 = double.MinValue, y1 = x1;
            for (var i = 0; i < outline.Length; i += 2) { x0 = Math.Min(x0, outline[i]); x1 = Math.Max(x1, outline[i]); y0 = Math.Min(y0, outline[i + 1]); y1 = Math.Max(y1, outline[i + 1]); }
            var around = new Extent(x0, y0, x1, y1); return Array.Exists(view._inFront, e => e.Meets(around));
        }

        private Point3d[] Points(CutLoop loop, int from, int to)
        {
            var points = new Point3d[to - from + 1];
            for (var i = 0; i < points.Length; i++) { var k = 2 * (from + i) % loop.Points.Length; points[i] = World(loop.Points[k], loop.Points[k + 1], _paper); }
            return points;
        }

        /// <summary>Some runs of a loop as one curve: bent where the plane cuts a round face, and straight from point to point elsewhere.</summary>
        private Curve Border(CutLoop loop, ReadOnlySpan<CutRun> runs)
        {
            var parts = new List<Curve>(); var points = new List<Point3d>();
            void Straight() { if (points.Count > 1) parts.Add(new PolylineCurve(points)); points.Clear(); }
            foreach (var (from, to, curves) in runs)
            {
                if (curves.Length == 0) points.AddRange(Points(loop, from, to).Skip(points.Count > 0 ? 1 : 0));
                foreach (var curve in curves)
                    if (curve.Degree == 1) { var flat = Bent(curve).Flat; if (points.Count == 0) points.Add(flat.PointAtStart); points.Add(flat.PointAtEnd); }
                    else
                    {
                        Straight(); if (!Trimmed(curve, curve.Knots[0], curve.Knots[^1], out var part, out var space)) throw new InvalidOperationException("A cut line could not be made."); space.Dispose();
                        var flat = Bent(curve).Flat; if (part is ArcCurve arc && !EndsLike(flat, arc)) { part.Dispose(); part = flat.DuplicateCurve(); } parts.Add(part);
                    }
            }
            Straight(); if (parts.Count == 1) return parts[0];
            var whole = new PolyCurve(); foreach (var part in parts) { if (!whole.AppendSegment(part)) throw new InvalidOperationException("The parts of a cut do not join."); part.Dispose(); }
            return whole;
        }

        /// <summary>Rounding moves the ends of an arc, most of one whose centre is far away, and each time that it is moved. For Rhino a border is open as soon
        /// as two parts miss each other by 2e-10.</summary>
        private static bool EndsLike(NurbsCurve exact, ArcCurve arc) =>
            arc.IsCompleteCircle || Math.Max(arc.PointAtStart.DistanceTo(exact.PointAtStart), arc.PointAtEnd.DistanceTo(exact.PointAtEnd)) + 1e-15 * arc.Radius < 1e-10;

        /// <summary>The border of the crop is no edge of the object.</summary>
        private List<SectionEdge> Edges(CutLoop loop)
        {
            var edges = new List<SectionEdge>(); var runs = loop.Runs; bool IsCrop(int run) => loop.Faces[runs[run].From] < 0;
            for (int from = 0, to; from < runs.Length; from = to)
            {
                for (to = from + 1; to < runs.Length && IsCrop(to) == IsCrop(from); to++) { }
                edges.Add(new(Border(loop, runs.AsSpan(from..to)), IsCrop(from) ? EdgeOrigin.Crop : EdgeOrigin.PhysicalCut));
            }
            return edges;
        }
    }
}
