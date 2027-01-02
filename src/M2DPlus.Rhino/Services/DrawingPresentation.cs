using M2DPlus.Core;
using M2DPlus.Core.Placement;
using M2DPlus.Core.Styling;
using M2DPlus.Rhino.Sections;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;
using System.Runtime.ExceptionServices;

namespace M2DPlus.Rhino.Services;

/// <summary>Previous-completed-set reuse per component, sharing a process-wide retention budget.</summary>
public sealed class DrawingCache : IDisposable
{
    private readonly SemaphoreSlim _solve = new(1);
    private readonly CompletedSetCache<ViewDrawing> _cache;
    /// <summary>Under this name M2D+ keeps what the component drew.</summary>
    internal Guid Component { get; } = Guid.NewGuid();
    public DrawingCache() : this(DrawingMemory.Budget) { }
    internal DrawingCache(CompletedSetBudget<ViewDrawing> budget) => _cache = new(budget);
    internal int LastMissCount { get; private set; }
    internal DrawingWorkerPool? Workers { get; init; }
    public void Clear() => _cache.Clear();
    public void Dispose() => _cache.Dispose();

    public Task<DrawingBatch> SolveAsync(LeaseEntry<PreparedScene>.Lease scene, RequestIdentity identity,
        IReadOnlyList<ViewRequest> views, NativeSettings settings, IReadOnlyList<Plane> targets,
        CancellationToken token, IProgress<JobProgress>? progress = null, IReadOnlyList<Plane>? sources = null)
    {
        var requests = views.ToArray(); var planes = targets.ToArray(); var sourcePlanes = sources?.ToArray(); settings = settings with { Component = Component };
        var epoch = _cache.Epoch;
        return Task.Run(() => SolveOwnedAsync(scene, identity, requests, settings, planes, token, progress, sourcePlanes, epoch));
    }

    private async Task<DrawingBatch> SolveOwnedAsync(LeaseEntry<PreparedScene>.Lease scene, RequestIdentity identity,
        IReadOnlyList<ViewRequest> views, NativeSettings settings, IReadOnlyList<Plane> targets,
        CancellationToken token, IProgress<JobProgress>? progress, IReadOnlyList<Plane>? sources, long epoch)
    {
        using (scene)
        {
            await _solve.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var keys = views.Select(v => ViewReuseKey.Create(scene.Value, v, settings)).ToArray();
                // Compatibility affects overlap remarks, never physical clips or HLD registration.
                var fallbackKeys = views.Select(v => ViewReuseKey.Create(scene.Value, v, settings, includeCompatibility: false)).ToArray();
                using var raw = _cache.Begin(keys, epoch, fallbackKeys);
                var misses = Enumerable.Range(0, views.Count).Where(i => !raw.IsHit(i)).ToArray();
                LastMissCount = misses.Length;
                if (misses.Length != 0)
                {
                    // Route/admission see the full request, including experimental engines. Advisory reclamation
                    // precedes fresh native admission; pinned latest sets cannot be discarded by memory pressure.
                    DrawingMemory.Budget.EvictAll();
                    using var fresh = await DrawingExecution.SolveBorrowedAsync(scene.Value, identity,
                        misses.Select(i => views[i]).ToArray(), settings, token, progress, Workers, views).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var bytes = fresh.Views.Select(DrawingMemory.Estimate).ToArray();
                    fresh.TransferTo(raw, misses, bytes);
                }
                token.ThrowIfCancellationRequested();
                progress?.Report(new(JobPhase.Output, 0, 0));
                var values = Enumerable.Range(0, views.Count).Select(i => raw[i]).ToArray();
                DrawingBatch? presented = null;
                try
                {
                    var overlapRemarks = Enumerable.Range(0, views.Count).Select(i => raw.PresentationState(i) as string[]).ToArray();
                    presented = DrawingPresentation.ApplySnapshot(values, identity, views, targets, scene.Value, sources,
                        Enumerable.Range(0, views.Count).Select(raw.IsHit).ToArray(),
                        // M2D+ does not look for cuts that overlap. In a large plan that takes longer than the drawing.
                        Enumerable.Range(0, views.Count).Select(i => raw.IsFallbackHit(i) && overlapRemarks[i] is null && !values[i].IntervalRan).ToArray(), overlapRemarks);
                    token.ThrowIfCancellationRequested();
                    for (var i = 0; i < views.Count; i++)
                        if (raw.IsFallbackHit(i) && presented.Views[i].Reuse == DrawingReuse.Reusable)
                            raw.SetPresentationState(i, presented.Views[i].Diagnostics.Where(SectionRegionEngine.IsOverlapDiagnostic).ToArray());
                    raw.Commit(v => v.Reuse == DrawingReuse.Reusable, token);
                    return presented;
                }
                catch { presented?.Dispose(); throw; }
            }
            finally { _solve.Release(); }
        }
    }
}
public static class DrawingPresentation
{
    internal static bool ExecutionDiagnostic(string text) => new[] { "Worker", "Admission:", "Compute:", "Raster threading:", M2DPlus.Core.Experimental.IntervalVisibility.IntervalPolicy.Label + " threading:", "Section work:", "In-process", "Route:", "culled " }.Any(p => text.StartsWith(p, StringComparison.Ordinal));
    public static Plane3 Plain(Plane p) => new(new(p.OriginX, p.OriginY, p.OriginZ),
        new(p.XAxis.X, p.XAxis.Y, p.XAxis.Z), new(p.YAxis.X, p.YAxis.Y, p.YAxis.Z));
    public static Plane RhinoPlane(Plane3 p) => new(new Point3d(p.Origin.X, p.Origin.Y, p.Origin.Z),
        new Vector3d(p.X.X, p.X.Y, p.X.Z), new Vector3d(p.Y.X, p.Y.Y, p.Y.Z));

    public static DrawingBatch Apply(DrawingBatch raw, RequestIdentity identity, IReadOnlyList<ViewRequest> views, IReadOnlyList<Plane> targets, IReadOnlyList<Plane>? sources = null)
        => ApplySnapshot(raw.Views, identity, views, targets, null, sources);

    internal static DrawingBatch ApplySnapshot(DrawingBatch raw, RequestIdentity identity, IReadOnlyList<ViewRequest> views, IReadOnlyList<Plane> targets,
        PreparedScene? scene, IReadOnlyList<Plane>? sources = null)
        => ApplySnapshot(raw.Views, identity, views, targets, scene, sources);

    internal static DrawingBatch ApplySnapshot(IReadOnlyList<ViewDrawing> raw, RequestIdentity identity, IReadOnlyList<ViewRequest> views, IReadOnlyList<Plane> targets,
        PreparedScene? scene, IReadOnlyList<Plane>? sources = null, IReadOnlyList<bool>? reused = null,
        IReadOnlyList<bool>? refreshOverlaps = null, IReadOnlyList<string[]?>? overlapRemarks = null)
    {
        // A reused drawing may come from an earlier scene: names, styles, ordinals and scene-wide notes are always the current ones.
        var metadata = scene?.SourceMetadata;
        var items = scene?.TransportLeaves.ToDictionary(l => l.Identity, l => l.SourceItem, StringComparer.Ordinal);
        int Item(string identity, int solved) => items is not null && items.TryGetValue(identity, out var item) ? item : solved;
        var placements = raw.Select((v, i) =>
        {
            var frame = v.Frame.IsValid ? v.Frame : new Rectangle3d(Plane.WorldXY, 1, 1);
            var plane = frame.Plane;
            var anchor = views[i].Cut is not null ? plane : views[i].Named?.Target is { } cameraTarget ? new Plane(plane.ClosestPoint(cameraTarget), plane.XAxis, plane.YAxis) :
                RhinoPlane(AnchorRules.Resolve(views[i].Kind, Plain(plane)));
            plane.ClosestParameter(anchor.Origin, out var dx, out var dy);
            return new PlacementView(Plain(anchor), new Frame2(frame.X.Min - dx, frame.Y.Min - dy, frame.X.Max - dx, frame.Y.Max - dy));
        }).ToArray();
        var plan = PlacementPlan.Create(placements, targets.Select(Plain).ToArray(), views.Select(v => v.Settings?.Gap ?? DistanceSetting.Auto).ToArray(), sources?.Select(Plain).ToArray());
        if (!plan.Success) throw new ArgumentException(plan.Error);
        var results = new List<ViewDrawing>();
        try
        {
            for (var i = 0; i < raw.Count; i++)
            {
                using var presentationReuse = new ReuseScope();
                var original = raw[i]; var settings = views[i].Settings;
                var target = plan.Views[i]; var transform = Transform.PlaneToPlane(RhinoPlane(target.Transform.Source), RhinoPlane(target.Transform.Target));
                var reusedView = reused?[i] == true;
                var refreshOverlap = refreshOverlaps?[i] == true;
                var retainedRemarks = overlapRemarks?[i];
                var result = new ViewDrawing { Name = views[i].Name, Error = original.Error, Frame = original.Frame, Reuse = original.Reuse, Reused = reusedView, Realization = original.Realization,
                    RasterRan = original.RasterRan, RasterPixel = original.RasterPixel, RasterTriangles = original.RasterTriangles,
                    RasterCandidates = original.RasterCandidates, RasterEstimatedBytes = original.RasterEstimatedBytes,
                    Report = scene is null ? original.Report : original.Report with { Normalisation = scene.Conversions }, Settings = settings, Seconds = reusedView ? 0 : original.Seconds, Tolerance = original.Tolerance,
                    NativeEdges = original.NativeEdges, NativeCalls = original.NativeCalls,
                    FastNativeSources = original.FastNativeSources,
                    CurvedCandidateEdges = original.CurvedCandidateEdges, NativeFragments = original.NativeFragments,
                    MultipleThreads = original.MultipleThreads, HiddenPoints = original.HiddenPoints, DuplicateSegments = original.DuplicateSegments,
                    ProjectingSegments = original.ProjectingSegments, EmptyNativeSlots = original.EmptyNativeSlots, ZeroLengthNativeSegments = original.ZeroLengthNativeSegments,
                    ToleranceDroppedPieces = original.ToleranceDroppedPieces, SubToleranceSourceEdges = original.SubToleranceSourceEdges,
                    SubToleranceBoundsGaps = original.SubToleranceBoundsGaps,
                    UncertainSectionComponents = original.UncertainSectionComponents };
                if (!reusedView) result.Phases.Include(original.Phases);
                using var phase = result.Phases.Start("Beyond/fade splitting");
                results.Add(result); result._diagnostics.AddRange(original.Diagnostics.Where(d => (metadata is null || !d.StartsWith("Style ", StringComparison.Ordinal)) &&
                    (!reusedView || !ExecutionDiagnostic(d)) && (!(refreshOverlap || retainedRemarks is not null) || !SectionRegionEngine.IsOverlapDiagnostic(d))));
                if (retainedRemarks is not null) result._diagnostics.AddRange(retainedRemarks);
                if (reusedView) result._diagnostics.Add($"Reused visibility from the previous completed set ({original.Realization}); engine counters describe the retained realization. Current work is presentation only.");
                var frame = original.Frame; frame.Transform(transform); result.Frame = frame;
                if (settings is not null) result._diagnostics.Add(settings.Describe());
                if (plan.Remark is { } remark) result._diagnostics.Add(remark);
                if (sources is { Count: > 0 } && targets.Count > 0)
                    result._diagnostics.Add(FormattableString.Invariant($"Placement: Source → Target (1:1); origins ({target.Transform.Source.Origin.X:0.###}, {target.Transform.Source.Origin.Y:0.###}, {target.Transform.Source.Origin.Z:0.###}) → ({target.Transform.Target.Origin.X:0.###}, {target.Transform.Target.Origin.Y:0.###}, {target.Transform.Target.Origin.Z:0.###})."));
                var range = settings is null ? null : new ViewRange(settings);
                var minVisible = settings?.MinVisible ?? 0;
                if (settings?.Hidden == false && minVisible > 0)
                {
                    minVisible = 0;
                    result._diagnostics.Add("min visible ignored with hidden = off; HLD did not compute the hidden evidence required to identify partly hidden sources.");
                }
                var plane = original.Frame.Plane; var toPlane = Transform.PlaneToPlane(plane, Plane.WorldXY);
                // Solved-hidden pieces are not drawn with hidden = off.
                var drawn = new List<(DrawingPiece Piece, double[] Crossings)>(original.Pieces.Count); var droppedUnresolved = 0;
                foreach (var piece in original.Pieces)
                    if (piece.SolvedClass != LineClass.Hidden || settings?.Hidden != false) drawn.Add((piece, Crossings(piece)));
                    else if (piece.Class == LineClass.Unresolved) droppedUnresolved++;
                if (droppedUnresolved != 0) result.Report = result.Report with { UncertainCount = original.Report.UncertainCount - droppedUnresolved };
                phase.Next("output construction");
                var parts = new List<DrawingPiece>[drawn.Count]; var collapsed = 0;
                try { Each(parts.Length, i => Cut(drawn[i].Piece, drawn[i].Crossings, parts[i] = new(1))); }
                finally { foreach (var part in parts) if (part is not null) result.Pieces.AddRange(part); }
                result.ProjectingSegments += collapsed;
                if (minVisible > 0)
                {
                    phase.Next("min visible");
                    result.MinVisible = minVisible;
                    var lines = result.Pieces.Where(p => p.Geometry is Curve).ToArray();
                    // A cut object is never ignored: its cut is never ignored, so neither are its lines.
                    var cut = original.Regions.SelectMany(r => r.Region.SourceIds).ToHashSet(StringComparer.Ordinal);
                    var ignored = MinVisibleRule.Evaluate(lines.Select(Line), minVisible, settings!.Tolerance, cut).Ignored;
                    foreach (var piece in lines)
                    {
                        if (piece.Class is not (LineClass.Visible or LineClass.Beyond or LineClass.FarClip) || !ignored.Contains(piece.SourceIdentity)) continue;
                        piece.Class = LineClass.Ignored; result.IgnoredPieces++;
                    }
                    result.IgnoredObjects = ignored.Count;
                    phase.Next("output construction");
                }
                Each(result.Pieces.Count, i => { if (!result.Pieces[i].Geometry.Transform(transform)) throw new InvalidOperationException("Placement failed."); });
                phase.Next("section restyle and output");
                SectionRegion Restyled(DrawingRegion r, bool diagnose)
                {
                    if (metadata is null) return r.Region;
                    var source = metadata.GetValueOrDefault(r.Region.SourceIds[0]) ?? r.Source;
                    var style = source.FromSectioner && views[i].Cut?.SectionerStyle is { HasStyle: true } sectioner ?
                        sectioner with { ObjectColour = source.Style.ObjectColour, ObjectPrintColour = source.Style.ObjectPrintColour } : source.Style;
                    if (diagnose) result._diagnostics.Add($"Style {r.Region.SourceIds[0]}: {source.Rule}; source={style.ObjectColour:x8}");
                    return r.Region with { Style = style };
                }
                var freshRegions = original.Regions.Select(r => Restyled(r, true)).ToArray();
                var overlapOnly = refreshOverlap ? original.OverlapOnlyRegions.Select(r => Restyled(r, false)).ToArray() : null;
                using var styledRegions = SectionRegionEngine.Restyle(freshRegions,
                    new SectionRequest(original.Frame.Plane, settings?.Tolerance ?? original.Tolerance, .001, Crop: views[i].Cut?.Crop,
                        Cuts: settings?.Cuts ?? M2DPlus.Core.Sections.CutMode.Separate, Hatch: settings?.Hatch ?? M2DPlus.Core.Sections.HatchMode.Styles),
                    reportOverlaps: refreshOverlap, overlapOnly: overlapOnly);
                result._diagnostics.AddRange(styledRegions.Diagnostics.Select(d => SectionRegionEngine.IsOverlapDiagnostic(d.Message) ?
                    $"{d.SourceId}: {d.Status}: {d.Message}" : d.Message));
                foreach (var region in styledRegions.Regions)
                {
                    var entry = original.Regions.Where(r => r.Region.SourceIds.Any(region.SourceIds.Contains))
                        .OrderBy(r => r.SourcePath, Comparer<int[]>.Create((a,b) => { for(var k=0;k<Math.Min(a.Length,b.Length);k++){var c=a[k].CompareTo(b[k]);if(c!=0)return c;}return a.Length.CompareTo(b.Length); })).First();
                    if (region.Status == M2DPlus.Core.Sections.SectionStatus.Uncertain)
                    {
                        foreach (var loop in region.Loops)
                        {
                            var curve = Move(loop.Curve);
                            Curve? depth = null;
                            try
                            {
                                depth = loop.Curve.DuplicateCurve();
                                result.Pieces.Add(new(curve, new PreparedLeaf(region.SourceIds[0], entry.SourcePath, curve)
                                    { Section = metadata?.GetValueOrDefault(region.SourceIds[0]) ?? entry.Source, SourceItem = Item(region.SourceIds[0], entry.SourceItem) },
                                    LineClass.Unresolved, depth));
                            }
                            catch { curve.Dispose(); depth?.Dispose(); throw; }
                        }
                        result.Report = result.Report with { UncertainCount = result.Report.UncertainCount + region.Loops.Count };
                        result.UncertainSectionComponents++;
                        continue;
                    }
                    SectionRegion? copy = SectionCoordinates.CopyRegion(region, transform);
                    Hatch? hatch = null;
                    try
                    {
                        hatch = (Hatch?)region.Hatch?.Duplicate();
                        if (hatch is not null && !hatch.Transform(transform)) throw new InvalidOperationException("Hatch placement failed.");
                        result.Regions.Add(new(copy with { Hatch = hatch }, (int[])entry.SourcePath.Clone())
                        { Source = metadata?.GetValueOrDefault(entry.Region.SourceIds[0]) ?? entry.Source, SourceItem = Item(entry.Region.SourceIds[0], entry.SourceItem) });
                        copy = null; hatch = null;
                    }
                    finally { copy?.Dispose(); hatch?.Dispose(); }
                }
                // Where a visible piece passes Beyond. Rhino's intersections only repeat when they run one after the other, in the order of the pieces.
                double[] Crossings(DrawingPiece piece)
                {
                    if (range?.Beyond is not double beyond || piece.Class != LineClass.Visible || piece.Geometry is not Curve ||
                        (piece.DepthGeometry ?? piece.Geometry) is not Curve depth) return [];
                    using var hits = Intersection.CurvePlane(depth, new Plane(plane.Origin - plane.Normal * beyond, plane.Normal), settings!.Tolerance);
                    return hits is null ? [] : hits.SelectMany(h => h.IsOverlap ? new[] { h.OverlapA.Min, h.OverlapA.Max } : [h.ParameterA]).ToArray();
                }
                // The parts of a solved piece, not placed yet.
                void Cut(DrawingPiece piece, double[] crossings, List<DrawingPiece> parts)
                {
                    var depth = piece.DepthGeometry ?? piece.Geometry;
                    if (piece.Geometry is not Curve curve) { Add(piece.Geometry.Duplicate(), depth.Duplicate()); return; }
                    var domain = curve.Domain;
                    var ends = crossings.Length == 0 ? [domain.Min, domain.Max] :
                        new[] { domain.Min, domain.Max }.Concat(crossings).Where(t => domain.IncludesParameter(t)).Distinct().Order().ToArray();
                    for (var j = 1; j < ends.Length; j++)
                    {
                        var interval = new Interval(ends[j - 1], ends[j]);
                        if (CurveIntervals.Trim(curve, interval) is { } part) Add(part, (depth as Curve)?.Trim(interval) ?? depth.Duplicate());
                        // Nothing to draw: a line that ends exactly where Beyond begins can cross it a rounding error before its end,
                        // and a line shorter than the tolerance can collapse to one point. Retain failures on real curves.
                        else if (Extent(curve, interval) <= original.Tolerance) Interlocked.Increment(ref collapsed);
                        else throw new InvalidOperationException(FormattableString.Invariant($"Range split failed: {curve.GetType().Name} domain={curve.Domain}; interval={interval}; endpoints={curve.PointAt(interval.Min)}/{curve.PointAt(interval.Max)}; len={curve.GetLength():R}"));
                    }

                    static double Extent(Curve curve, Interval interval)
                    {
                        var start = curve.PointAt(interval.Min);
                        return Math.Max(start.DistanceTo(curve.PointAt(interval.Mid)), start.DistanceTo(curve.PointAt(interval.Max)));
                    }
                    void Add(GeometryBase part, GeometryBase depthPart)
                    {
                        try
                        {
                            var box = depthPart.GetBoundingBox(toPlane);
                            var span = new DepthInterval(-box.Max.Z, -box.Min.Z);
                            var kind = piece.Class;
                            if (range?.Beyond is not null && part is Curve && kind == LineClass.Visible &&
                                range.Classify(depthPart is Curve c ? -plane.DistanceTo(c.PointAt(c.Domain.Mid)) : span.Representative, false) == RangeClassification.Beyond) kind = LineClass.Beyond;
                            parts.Add(new(piece, part, depthPart, kind, metadata?.GetValueOrDefault(piece.SourceIdentity) ?? piece.Source, Item(piece.SourceIdentity, piece.SourceItem))
                            { Depths = span, Intensity = range?.Intensity(span, kind) ?? 1 });
                        }
                        catch { part.Dispose(); depthPart.Dispose(); throw; }
                    }
                }
                // One rule line per curve piece, in drawing-plane coordinates. Drawn pieces at least as long as the
                // threshold keep their object and need no outline; hidden ones only need their 2D extent.
                MinVisiblePiece Line(DrawingPiece piece)
                {
                    var c = (Curve)piece.Geometry; var source = piece.SourceIdentity;
                    var role = piece.Class switch { LineClass.Visible or LineClass.Profile or LineClass.Beyond or LineClass.FarClip => MinVisibleRole.Drawn,
                        LineClass.Hidden => MinVisibleRole.Hidden, _ => MinVisibleRole.Unresolved };
                    if (role != MinVisibleRole.Drawn)
                    {
                        var box = c.GetBoundingBox(toPlane);
                        return new(source, role, [new(box.Min.X, box.Min.Y), new(box.Max.X, box.Max.Y)], 0);
                    }
                    var length = c.GetLength();
                    IReadOnlyList<Point2> points;
                    if (length >= minVisible || c is LineCurve) points = [At(c.PointAtStart), At(c.PointAtEnd)];
                    else if (c.TryGetPolyline(out var polyline)) points = polyline.Select(At).ToArray();
                    else
                    {
                        using var approximation = c.ToPolyline(Math.Max(settings!.Tolerance, 1e-9), .1, 0, 0);
                        points = approximation is not null && approximation.TryGetPolyline(out var sampled) && sampled.Count >= 2
                            ? sampled.Select(At).ToArray() : [At(c.PointAtStart), At(c.PointAtEnd)];
                    }
                    return new(source, role, points, length);
                }
                Point2 At(Point3d p) { plane.ClosestParameter(p, out var u, out var v); return new(u, v); }
                Curve Move(Curve c) { var copy = c.DuplicateCurve(); if (!copy.Transform(transform)) { copy.Dispose(); throw new InvalidOperationException("Region placement failed."); } return copy; }
                if (!presentationReuse.Reusable) result.Reuse = DrawingReuse.NonReusable;
            }
            return new DrawingBatch(identity, results);
        }
        catch { foreach (var view in results) view.Dispose(); throw; }
    }

    /// <summary>Runs a step for every index on several threads. A step may only touch geometry that no other step touches.
    /// When some fail, the first in order is thrown, however the threads ran.</summary>
    internal static void Each(int count, Action<int> step)
    {
        var gate = new object(); var first = count; Exception? failure = null;
        Parallel.For(0, count, i =>
        {
            try { step(i); }
            catch (Exception error) { lock (gate) if (i < first) { first = i; failure = error; } }
        });
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
    }
}
