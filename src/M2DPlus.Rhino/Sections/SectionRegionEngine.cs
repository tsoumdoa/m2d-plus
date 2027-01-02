using M2DPlus.Core.Sections;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;

namespace M2DPlus.Rhino.Sections;

/// <summary>Detached compute only. No RhinoDoc, scene, scheduler, GH, or visibility calls.</summary>
public static class SectionRegionEngine
{
    /// <summary>Gives certified cut regions their style, and merges them where asked. A region that is not merged keeps the loops, edges
    /// and area it was cut with, and only its hatch is new. Visibility is unaffected by either policy.</summary>
    internal static SectionResult Restyle(IReadOnlyList<SectionRegion> regions, SectionRequest request,
        Func<Curve[], Plane, double, CurveBooleanRegions?>? arrangement = null, bool reportOverlaps = false,
        IReadOnlyList<SectionRegion>? overlapOnly = null)
        => SectionCoordinates.Restyle(regions, request, arrangement, reportOverlaps, overlapOnly);

    internal static SectionResult RestyleLocal(IReadOnlyList<SectionRegion> regions, SectionRequest request,
        Func<Curve[], Plane, double, CurveBooleanRegions?>? arrangement = null, bool reportOverlaps = false,
        IReadOnlyList<SectionRegion>? overlapOnly = null)
    {
        var result = new SectionResult(); var candidates = new List<Candidate>();
        var withheldRegions = overlapOnly is null ? null : new HashSet<SectionRegion>(overlapOnly, ReferenceEqualityComparer.Instance);
        try
        {
            foreach (var region in regions.Concat(overlapOnly ?? []))
            {
                var withheld = withheldRegions?.Contains(region) == true;
                try
                {
                    var style = SectionPolicy.EffectiveStyle(region.Style, request.Hatch);
                    ValidateStyle(style);
                    if (region.Status == SectionStatus.OutlineOnly)
                    {
                        if (!withheld) result.Regions.Add(SectionCoordinates.CopyRegion(region, Transform.Identity) with { Style = style });
                        continue;
                    }
                    if (region.Status == SectionStatus.Uncertain || region.Loops.Any(l => !l.Curve.IsClosed))
                        throw new SectionFailure("Restyle requires certified closed material loops.", reusable: true);
                    candidates.Add(new(region, style, request.Tolerance)
                        { OverlapStyle = reportOverlaps ? SectionPolicy.EffectiveStyle(region.Style, HatchMode.Styles) : null, OverlapOnly = withheld });
                }
                catch (Exception ex) when (ex is SectionFailure || ex is ArgumentException || ex is InvalidOperationException)
                {
                    Services.ReuseScope.Caught(ex);
                    if (!withheld) RefuseRestyle(result, region, ex.Message);
                    else
                    {
                        Services.ReuseScope.Failed();
                        result.Diagnostics.Add(new(SectionPolicy.MembershipKey(region.SourceIds), SectionStatus.Uncertain, OverlapFailure + " " + ex.Message));
                    }
                }
            }
            if (reportOverlaps) ReportOverlaps(candidates, request, result);
            foreach (var candidate in candidates.Where(c => c.OverlapOnly)) candidate.Dispose();
            candidates.RemoveAll(c => c.OverlapOnly);
            if (request.Cuts == CutMode.Merge) candidates = Merge(candidates, request, result, arrangement);
            var ordinal = 0;
            foreach (var candidate in candidates)
            {
                try
                {
                    result.Regions.Add(Build(candidate, $"presentation/{ordinal++}", request));
                }
                catch (Exception ex) when (ex is SectionFailure || ex is ArgumentException || ex is InvalidOperationException)
                {
                    Services.ReuseScope.Caught(ex);
                    // These are uncertainty markers, never material regions. The
                    // presenter routes their loops to '?' and publishes no hatch.
                    using var refused = new SectionRegion($"presentation/{ordinal++}", candidate.Boundary(), null, candidate.Sources,
                        candidate.Style, SectionStatus.Uncertain, 0, ex.Message);
                    RefuseRestyle(result, refused, ex.Message);
                }
            }
            return result;
        }
        catch { result.Dispose(); throw; }
        finally { foreach (var candidate in candidates) candidate.Dispose(); }
    }

    internal static void RefuseRestyle(SectionResult result, SectionRegion region, string reason)
    {
        var message = $"Unresolved section presentation: {SectionPolicy.MembershipKey(region.SourceIds)}; {reason}; outline only, no hatch.";
        result.Regions.Add(SectionCoordinates.CopyRegion(region, Transform.Identity) with { Status = SectionStatus.Uncertain, Area = 0, Uncertainty = message });
        result.Diagnostics.Add(new(SectionPolicy.MembershipKey(region.SourceIds), SectionStatus.Uncertain, message));
    }
    /// <summary>One fill to publish. It is a face that was just cut or merged, or a region that was cut before. Such a region is only borrowed,
    /// and its face is made again when a merge or an overlap report asks for it.</summary>
    private sealed class Candidate : IDisposable
    {
        private readonly double _tolerance; private readonly Curve[] _physical = []; private Brep? _face; private double? _area;
        internal Candidate(Brep face, string[] sources, SectionStyleSnapshot style, Curve[] physical) { _face = face; Sources = sources; Style = style; _physical = physical; }
        internal Candidate(SectionRegion cut, SectionStyleSnapshot style, double tolerance) { Cut = cut; Sources = cut.SourceIds.ToArray(); Style = style; _tolerance = tolerance; }
        internal SectionRegion? Cut { get; }
        internal string[] Sources { get; }
        internal SectionStyleSnapshot Style { get; }
        internal SectionStyleSnapshot? OverlapStyle { get; init; }
        internal bool OverlapOnly { get; init; }
        internal Brep Face => _face ??= Planar(Cut!, _tolerance);
        internal double Area => _area ??= Cut?.Area ?? SectionGeometry.Area(Face);
        internal IEnumerable<Curve> Physical => Cut is null ? _physical : Cut.Loops.SelectMany(l => l.Edges).Where(e => (e.Origin & EdgeOrigin.PhysicalCut) != 0).Select(e => e.Curve);
        /// <summary>Copies of the loops, without their edges.</summary>
        internal SectionLoop[] Boundary() => Cut is null ? Face.Loops.Select(l => new SectionLoop(l.To3dCurve(), l.LoopType == BrepLoopType.Inner, [])).ToArray()
            : Cut.Loops.Select(l => new SectionLoop(l.Curve.DuplicateCurve(), l.IsHole, [])).ToArray();
        internal BoundingBox Bounds(Transform toPlane)
        {
            if (Cut is null) return Face.GetBoundingBox(toPlane);
            var bounds = BoundingBox.Empty; foreach (var loop in Cut.Loops) bounds.Union(loop.Curve.GetBoundingBox(toPlane));
            return bounds;
        }
        public void Dispose() { _face?.Dispose(); foreach (var curve in _physical) curve.Dispose(); }

        private static Brep Planar(SectionRegion region, double tolerance)
        {
            var faces = Brep.CreatePlanarBreps(region.Loops.Select(l => l.Curve), tolerance);
            if (faces is null || faces.Length == 0) throw new SectionFailure("Restyle region failed.", reusable: false);
            if (faces.Length == 1 && faces[0].Loops.Count == region.Loops.Count &&
                faces[0].Loops.Count(l => l.LoopType == BrepLoopType.Inner) == region.Loops.Count(l => l.IsHole) &&
                Math.Abs(SectionGeometry.Area(faces[0]) - region.Area) <= SectionGeometry.AreaError(region.Area, tolerance)) return faces[0];
            foreach (var face in faces) face.Dispose();
            throw new SectionFailure("Restyle changed certified material area or loop topology.", reusable: false);
        }
    }

    /// <summary>Worker threads for per-source cutting. Never used for native visibility or for validation. Tests set 1 for a serial run.</summary>
    // Serial by default: RhinoCommon Intersection.CurveCurve is not repeatable under concurrency (perf-f FINDINGS §5).
    // The gate covers the known calls, but the parallel gain is small (L 5.7 s, M plan 1.9 s). Determinism first.
    internal static int Parallelism { get; set; } = 1;
    internal static Action<string>? BuildingRegionForTests { get; set; }
    private static long _overlapPasses;
    internal static long OverlapPasses => Interlocked.Read(ref _overlapPasses);
    private static int _liveOutcomes;
    /// <summary>Per-source results not yet merged or disposed; zero whenever no Compute is running.</summary>
    internal static int LiveOutcomes => Volatile.Read(ref _liveOutcomes);

    public static SectionResult Compute(IEnumerable<SectionSource> sources, SectionRequest request,
        CancellationToken cancellationToken = default, bool prepareVisibility = false, Plane? farPlane = null, M2DPlus.Rhino.Services.PhaseTimings? phases = null) =>
        Compute(sources, request, null, cancellationToken, prepareVisibility, farPlane, phases);

    /// <param name="verdicts">The scene's validation verdicts; null shares verdicts within this call only.</param>
    internal static SectionResult Compute(IEnumerable<SectionSource> sources, SectionRequest request, SectionVerdictCache? verdicts,
        CancellationToken cancellationToken, bool prepareVisibility = false, Plane? farPlane = null, M2DPlus.Rhino.Services.PhaseTimings? phases = null)
        => SectionCoordinates.Compute(sources, request, verdicts, cancellationToken, prepareVisibility, farPlane, phases);

    internal static SectionResult ComputeLocal(IEnumerable<SectionSource> sources, SectionRequest request, SectionVerdictCache? verdicts,
        CancellationToken cancellationToken, bool prepareVisibility, Plane? farPlane, M2DPlus.Rhino.Services.PhaseTimings? phases)
    {
        SectionGeometry.Validate(request);
        var ordered = sources.OrderBy(s => s.Id, StringComparer.Ordinal).ToArray();
        if (ordered.Any(s => string.IsNullOrWhiteSpace(s.Id)) || ordered.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() != ordered.Length)
            throw new ArgumentException("Source ids must be nonempty and unique.");
        var result = new SectionResult();
        var candidates = new List<Candidate>();
        using var transient = verdicts is null ? new SectionVerdictCache() : null;
        // A unique canonical source cannot reuse a pair across local cuts in this pass. Avoid hashing all of its
        // duplicated faces just to populate a single-use cache. Exact face content still keys every admitted reuse.
        var repeated = ordered.Where(s => s.Canonical is not null).GroupBy(s => (s.Canonical!.Key, s.Canonical.Scale))
            .Where(g => g.Skip(1).Any()).Select(g => g.Key).ToHashSet();
        try
        {
            // Validation verdicts are settled first, one at a time on this thread, so no verdict can depend on
            // which worker asked first or on what other workers were doing at the time.
            var verdict = new string[ordered.Length];
            var validationTimer = System.Diagnostics.Stopwatch.StartNew();
            var intersections = repeated.Count == 0 ? null : new SectionIntersectionCache();
            try
            {
                for (var i = 0; i < ordered.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    verdict[i] = SectionGeometry.Verdict(ordered[i], request.Tolerance, verdicts ?? transient!,
                        SectionValidation.For(request, prepareVisibility ? farPlane : null),
                        ordered[i].Canonical is { } canonical && repeated.Contains((canonical.Key, canonical.Scale)) ? intersections : null);
                }
            }
            finally { intersections?.Dispose(); }
            phases?.Add("section validation", validationTimer.Elapsed.TotalSeconds); // Nested in sections.
            // Pure geometry on separately owned copies: no document, live object, scheduler or native visibility call.
            SourceOutcome Process(int index)
            {
                var source = ordered[index];
                cancellationToken.ThrowIfCancellationRequested();
                var outcome = new SourceOutcome(source.Id);
                var outlineOrdinals = new Dictionary<string, int>(StringComparer.Ordinal);
                using var shared = new SharedSource(source, request, verdict[index]);
                try
                {
                    var style = SectionPolicy.EffectiveStyle(source.Style, request.Hatch);
                    ValidateStyle(style);
                    if (request.Hatch == HatchMode.Styles && source.Style.Background == BackgroundMode.Viewport)
                        outcome.Diagnostics.Add(new(source.Id, SectionStatus.Crossing, "Viewport background resolved to object display colour."));
                    if (prepareVisibility)
                    {
                        var trimTimer = System.Diagnostics.Stopwatch.StartNew();
                        var visibility = PhysicalSectionClipper.Clip(shared, request, farPlane);
                        if (phases is not null) lock (phases) phases.Add("route C trim", trimTimer.Elapsed.TotalSeconds); // Summed CPU when parallel.
                        outcome.Visibility = visibility;
                        outcome.Diagnostics.AddRange(visibility.Diagnostics);
                    }
                    var components = shared.Components(); // Borrowed: shared with the visibility clip.
                    {
                        for (var i = 0; i < components.Count; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var component = components[i];
                            var firstCandidate = outcome.Candidates.Count; var firstOutline = outcome.Outlines.Count;
                            try
                            {
                                var classification = shared.ClassifyNear(source.Id, i, component, out var evidence);
                                using var certificate = evidence;
                                outcome.Components.Add(classification);
                                var stable = classification.Certificate.StartsWith(StableSectionCertificate.Route, StringComparison.Ordinal);
                                if (stable) outcome.Diagnostics.Add(new(source.Id, SectionStatus.Crossing, classification.Certificate));
                                if (classification.Status == SectionStatus.Uncertain)
                                {
                                    outcome.Diagnostics.Add(new(source.Id, SectionStatus.Uncertain, classification.Certificate));
                                    outcome.Refusals.Add(new(source.Id, component.DuplicateBrep()));
                                }
                                if (classification.Status != SectionStatus.Crossing) continue;
                                var loops = certificate?.Loops.Select(c => c.DuplicateCurve()).ToArray() ?? SectionGeometry.Intersections(component, request.Plane, request.Tolerance);
                                try
                                {
                                    if (loops.Length == 0) throw new SectionFailure("Crossing certificate has no transverse intersection.", reusable: false);
                                    if (!component.IsSolid)
                                    {
                                        AddOutlines(source.Id, loops, style, request, outcome.Outlines, outlineOrdinals);
                                        outcome.Diagnostics.Add(new(source.Id, SectionStatus.OutlineOnly, "Open source: section outline only, Hatch null."));
                                        continue;
                                    }
                                    if (stable)
                                    {
                                        // The slab/winding proof authorizes the planar region independently.
                                        // Visibility preparation retains its own quarantine on any trim failure.
                                    }
                                    else if (prepareVisibility)
                                    {
                                        if (!outcome.Visibility!.Succeeded && !(farPlane is { } fp && -request.Plane.DistanceTo(fp.Origin) <= request.Tolerance))
                                        {
                                            // Another component can invalidate whole-source
                                            // visibility preparation. Recheck this component's
                                            // near cap independently before publishing its cut.
                                            var checkDiagnostics = new List<SectionDiagnostic>();
                                            var clipped = PhysicalSectionClipper.Halfspace(source.Id, component, request, checkDiagnostics);
                                            foreach (var piece in clipped) piece.Dispose();
                                            if (checkDiagnostics.Count != 0) throw new SectionFailure("Crossing trim/cap could not be certified.", reusable: true);
                                        }
                                    }
                                    else
                                    {
                                        var checkDiagnostics = new List<SectionDiagnostic>();
                                        var clipped = PhysicalSectionClipper.Halfspace(source.Id, component, request, checkDiagnostics);
                                        foreach (var piece in clipped) piece.Dispose();
                                        if (checkDiagnostics.Count != 0) throw new SectionFailure("Crossing trim/cap could not be certified.", reusable: true);
                                    }
                                    var regions = SectionGeometry.PlanarRegions(loops, request);
                                    try
                                    {
                                        foreach (var region in regions)
                                        foreach (var cropped in Crop(region, request))
                                            outcome.Candidates.Add(new(cropped, new[] { source.Id }, style, loops.Select(l => l.DuplicateCurve()).ToArray()));
                                    }
                                    finally { foreach (var region in regions) region.Dispose(); }
                                }
                                finally { foreach (var loop in loops) loop.Dispose(); }
                            }
                            catch (Exception ex) when (ex is SectionFailure || ex is ArgumentException || ex is InvalidOperationException)
                            {
                                Services.ReuseScope.Caught(ex);
                                foreach (var candidate in outcome.Candidates.Skip(firstCandidate)) candidate.Dispose();
                                outcome.Candidates.RemoveRange(firstCandidate, outcome.Candidates.Count-firstCandidate);
                                foreach (var outline in outcome.Outlines.Skip(firstOutline)) outline.Dispose();
                                outcome.Outlines.RemoveRange(firstOutline, outcome.Outlines.Count-firstOutline);
                                outcome.Refusals.Add(new(source.Id, component.DuplicateBrep()));
                                outcome.Diagnostics.Add(new(source.Id, SectionStatus.Unsupported, $"Component {i}: {ex.Message}"));
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is SectionFailure || ex is ArgumentException || ex is InvalidOperationException)
                {
                    Services.ReuseScope.Caught(ex);
                    outcome.DropRegions();
                    foreach (var refusal in outcome.Refusals) refusal.Dispose(); outcome.Refusals.Clear();
                    outcome.Refusals.Add(new(source.Id, source.Geometry.Duplicate()));
                    outcome.Diagnostics.Add(new(source.Id, SectionStatus.Unsupported, ex.Message));
                }
                catch { outcome.Dispose(); throw; }
                return outcome;
            }
            var outcomes = new SourceOutcome?[ordered.Length];
            try
            {
                var threads = Math.Min(Parallelism, ordered.Length);
                if (threads > 1)
                    Parallel.For(0, ordered.Length, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cancellationToken },
                        i => outcomes[i] = Process(i));
                else for (var i = 0; i < ordered.Length; i++) outcomes[i] = Process(i);
            }
            catch (Exception ex)
            {
                // Parallel.For has joined every worker by now, so no outcome can appear after this sweep.
                foreach (var outcome in outcomes) outcome?.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                if (ex is AggregateException aggregate)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(aggregate.Flatten().InnerExceptions[0]).Throw();
                throw;
            }
            // Merge in source order, so serial and parallel runs build identical lists.
            foreach (var outcome in outcomes)
            {
                if (outcome!.Visibility is { } visibility) result.Visibility.Add(outcome.Id, visibility);
                result.Diagnostics.AddRange(outcome.Diagnostics); result.Components.AddRange(outcome.Components);
                result.Regions.AddRange(outcome.Outlines); candidates.AddRange(outcome.Candidates);
                result.Refusals.AddRange(outcome.Refusals);
                outcome.Transfer();
            }
            cancellationToken.ThrowIfCancellationRequested();
            ReportOverlaps(candidates, request, result);
            if (request.Cuts == CutMode.Merge) candidates = Merge(candidates, request, result);
            var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var candidate in candidates.OrderBy(c => SectionPolicy.MembershipKey(c.Sources), StringComparer.Ordinal)
                .ThenBy(c => c.Face.GetBoundingBox(Transform.PlaneToPlane(request.Plane, Plane.WorldXY)).Min.X)
                .ThenBy(c => c.Face.GetBoundingBox(Transform.PlaneToPlane(request.Plane, Plane.WorldXY)).Min.Y)
                .ThenBy(c => c.Area))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = SectionPolicy.MembershipKey(candidate.Sources);
                var ordinal = ordinals.GetValueOrDefault(key);
                ordinals[key] = ordinal + 1;
                try { BuildingRegionForTests?.Invoke(key); result.Regions.Add(Build(candidate, $"{key}/region/{ordinal}", request)); }
                catch (Exception ex) when (ex is SectionFailure || ex is ArgumentException || ex is InvalidOperationException)
                {
                    Services.ReuseScope.Caught(ex);
                    // ReportOverlaps already saw this material face. Keep its certified planar loops even
                    // when provenance/hatch construction refuses publication, so a style refresh sees it too.
                    if (ex is SectionFailure { Reusable: true })
                        result.OverlapOnlyRegions.Add(OverlapRegion(candidate, $"{key}/refused/{ordinal}"));
                    foreach (var sourceId in candidate.Sources)
                    {
                        result.Diagnostics.Add(new(sourceId, SectionStatus.Unsupported, ex.Message));
                        foreach (var loop in candidate.Face.Loops) result.Refusals.Add(new(sourceId, loop.To3dCurve()));
                    }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch { result.Dispose(); throw; }
        finally { foreach (var candidate in candidates) candidate.Dispose(); }
    }

    /// <summary>One source's share of the result. Owns its geometry until merged (Transfer) or abandoned (Dispose).</summary>
    private sealed class SourceOutcome
    {
        private int _live = 1;
        public string Id { get; }
        public PhysicalClipResult? Visibility;
        public readonly List<SectionDiagnostic> Diagnostics = new();
        public readonly List<ComponentClassification> Components = new();
        public readonly List<Candidate> Candidates = new();
        public readonly List<SectionRegion> Outlines = new();
        public readonly List<SectionRefusal> Refusals = new();
        public SourceOutcome(string id) { Id = id; Interlocked.Increment(ref _liveOutcomes); }
        public void DropRegions()
        {
            foreach (var candidate in Candidates) candidate.Dispose(); Candidates.Clear();
            foreach (var outline in Outlines) outline.Dispose(); Outlines.Clear();
        }
        public void Transfer() { if (Interlocked.Exchange(ref _live, 0) == 1) Interlocked.Decrement(ref _liveOutcomes); }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _live, 0) != 1) return;
            Visibility?.Dispose(); DropRegions(); foreach (var refusal in Refusals) refusal.Dispose(); Interlocked.Decrement(ref _liveOutcomes);
        }
    }

    private static void ValidateStyle(SectionStyleSnapshot style)
    {
        if (StyleAdmission(style) is { } refusal) throw new SectionFailure(refusal, reusable: true);
    }

    // Shared with visibility identity: only admission can withhold physical clips. Valid presentation
    // values (colours, widths, scale/rotation/origin) are reapplied without recomputing geometry.
    internal static string? StyleAdmission(SectionStyleSnapshot style)
    {
        if (!double.IsFinite(style.Scale) || style.Scale <= 0 || !double.IsFinite(style.Rotation) ||
            !double.IsFinite(style.PatternOrigin.X) || !double.IsFinite(style.PatternOrigin.Y) ||
            !double.IsFinite(style.Boundary.WidthScale) || style.Boundary.WidthScale <= 0 ||
            style.Boundary.LinetypeSegments.Any(d => !double.IsFinite(d)))
            return "Invalid resolved hatch scale, rotation or origin.";
        if (style.Pattern is { Solid: false } pattern && (pattern.Lines.Count == 0 || pattern.Lines.Any(l =>
            !double.IsFinite(l.Angle) || !double.IsFinite(l.Base.X) || !double.IsFinite(l.Base.Y) ||
            !double.IsFinite(l.Offset.X) || !double.IsFinite(l.Offset.Y) || l.Offset.X == 0 && l.Offset.Y == 0 ||
            l.Dashes.Any(d => !double.IsFinite(d))))) return "Invalid resolved pattern definition.";
        return null;
    }

    private static List<Brep> Crop(Brep region, SectionRequest request)
    {
        if (request.Crop is not { } rectangle) return new() { region.DuplicateBrep() };
        using var crop = rectangle.ToNurbsCurve();
        using var split = region.Faces[0].Split(new[] { crop }, request.Tolerance);
        if (split is null) throw new SectionFailure("Region-level crop split failed.", reusable: false);
        var result = new List<Brep>();
        try
        {
            foreach (var face in split.Faces)
            {
                var piece = face.DuplicateFace(false);
                if (crop.Contains(SectionGeometry.Interior(piece, request.Tolerance), request.Plane, request.Tolerance) == PointContainment.Outside)
                { piece.Dispose(); continue; }
                var area = SectionGeometry.Area(piece);
                if (area <= request.Tolerance * request.Tolerance) { piece.Dispose(); throw new SectionFailure("Crop produced a tolerance-size sliver.", reusable: true); }
                result.Add(piece);
            }
            var originalArea = SectionGeometry.Area(region);
            if (result.Sum(SectionGeometry.Area) > originalArea + SectionGeometry.AreaError(originalArea, request.Tolerance))
                throw new SectionFailure("Crop increased material area.", reusable: false);
            return result;
        }
        catch { foreach (var piece in result) piece.Dispose(); throw; }
    }

    private static SectionRegion Build(Candidate candidate, string id, SectionRequest request)
    {
        if (candidate.Cut is { } cut)
        {
            var hatch = SectionHatches.Build(cut.Loops, candidate.Style, request.Plane, request.PatternPlane);
            try { return SectionCoordinates.CopyRegion(cut, Transform.Identity) with { Id = id, Hatch = hatch, Style = candidate.Style, Status = SectionStatus.Crossing, Uncertainty = null }; }
            catch { hatch?.Dispose(); throw; }
        }
        var loops = new List<SectionLoop>();
        using var crop = request.Crop?.ToNurbsCurve();
        var references = candidate.Physical.Select(c => (c, EdgeOrigin.PhysicalCut)).ToList();
        if (crop is not null) references.Add((crop, EdgeOrigin.Crop));
        try
        {
            foreach (var loop in candidate.Face.Loops.OrderBy(l => l.LoopType == BrepLoopType.Outer ? 0 : 1))
            {
                var curve = loop.To3dCurve();
                var edges = new List<SectionEdge>();
                try
                {
                    var segments = curve.DuplicateSegments();
                    // These faces are constructed exclusively from physical loops, crop, and
                    // their planar arrangement. Unmatched intervals inherit physical ancestry;
                    // native periodic reparameterization need not reproduce a CurveCurve overlap.
                    // Crop matches still override that ancestry (and retain dual origins).
                    try { foreach (var segment in segments) edges.AddRange(EdgeProvenance.Split(segment, references, request.Tolerance, EdgeOrigin.PhysicalCut)); }
                    finally { foreach (var segment in segments) segment.Dispose(); }
                    if (edges.Any(e => e.Origin == EdgeOrigin.None))
                        throw new SectionFailure("Unattributed section boundary interval.", reusable: true);
                    loops.Add(new(curve, loop.LoopType == BrepLoopType.Inner, edges));
                }
                catch { curve.Dispose(); foreach (var edge in edges) edge.Dispose(); throw; }
            }
            return new(id, loops, SectionHatches.Build(loops, candidate.Style, request.Plane, request.PatternPlane), candidate.Sources,
                candidate.Style, SectionStatus.Crossing, candidate.Area, null);
        }
        catch { foreach (var loop in loops) loop.Dispose(); throw; }
    }

    private static void AddOutlines(string id, IEnumerable<Curve> curves, SectionStyleSnapshot style,
        SectionRequest request, List<SectionRegion> target, Dictionary<string, int> ordinals)
    {
        using var crop = request.Crop?.ToNurbsCurve();
        foreach (var curve in curves)
        {
            Curve[] parts = [];
            if (crop is not null)
            {
                double[] parameters;
                using (SectionGeometry.CurveIntersectionGate.Enter())
                {
                    using var events = Intersection.CurveCurve(curve, crop, request.Tolerance, request.Tolerance);
                    parameters = events.SelectMany(e => e.IsOverlap ? new[] { e.OverlapA.T0, e.OverlapA.T1 } : new[] { e.ParameterA }).ToArray();
                }
                parts = curve.Split(parameters) ?? [];
            }
            // Rhino hands back no parts at all where nothing crosses the crop.
            if (parts.Length == 0) parts = [curve.DuplicateCurve()];
            foreach (var part in parts)
            {
                if (crop is not null && crop.Contains(part.PointAtNormalizedLength(.5), request.Plane, request.Tolerance) == PointContainment.Outside)
                { part.Dispose(); continue; }
                var ordinal = ordinals.GetValueOrDefault(id);
                ordinals[id] = ordinal + 1;
                target.Add(new($"{SectionPolicy.MembershipKey(new[] { id })}/outline/{ordinal}",
                    new[] { new SectionLoop(part, false, new[] { new SectionEdge(part.DuplicateCurve(), EdgeOrigin.PhysicalCut) }) },
                    null, new[] { id }, style, SectionStatus.OutlineOnly, 0, "Open geometry has no material fill."));
            }
        }
    }

    // Build all atomic cells, select those lying in source material, then combine the selected cells.
    // This preserves holes even where another object's outer loop crosses them.
    private static List<Candidate> Merge(List<Candidate> candidates, SectionRequest request, SectionResult result,
        Func<Curve[], Plane, double, CurveBooleanRegions?>? arrangement = null)
    {
        var groups = new List<List<Candidate>>();
        foreach (var candidate in candidates)
        {
            var group = groups.FirstOrDefault(g => SectionPolicy.Compatible(g[0].Style, candidate.Style));
            if (group is null) groups.Add(new() { candidate }); else group.Add(candidate);
        }
        var merged = new List<Candidate>(); var spent = new List<Candidate>();
        try
        {
            foreach (var group in groups)
            {
                if (group.Count == 1) { merged.Add(group[0]); continue; }
                var groupStart = merged.Count;
                var boundaries = group.SelectMany(c => c.Boundary()).Select(l => l.Curve).ToArray();
                try
                {
                    using var atomic = arrangement is null ? Curve.CreateBooleanRegions(boundaries, request.Plane, false, request.Tolerance) :
                        arrangement(boundaries, request.Plane, request.Tolerance);
                    if (atomic is null) throw new SectionFailure("Style-compatible union arrangement failed.", reusable: false);
                    var seeds = new List<Point3d>();
                    for (var i = 0; i < atomic.RegionCount; i++)
                    {
                        var loops = atomic.RegionCurves(i);
                        try
                        {
                            var faces = SectionGeometry.PlanarRegions(loops, request);
                            try { foreach (var face in faces) { var point = SectionGeometry.Interior(face, request.Tolerance); if (group.Any(c => SectionGeometry.Contains(c.Face, point, request.Tolerance))) seeds.Add(point); } }
                            finally { foreach (var face in faces) face.Dispose(); }
                        }
                        finally { foreach (var curve in loops) curve.Dispose(); }
                    }
                    using var union = Curve.CreateBooleanRegions(boundaries, request.Plane, seeds, true, request.Tolerance);
                    if (union is null || union.RegionCount == 0) throw new SectionFailure("Style-compatible region union failed.", reusable: false);
                    for (var i = 0; i < union.RegionCount; i++)
                    {
                        var loops = union.RegionCurves(i);
                        try
                        {
                            var faces = SectionGeometry.PlanarRegions(loops, request);
                            foreach (var face in faces)
                            {
                                var members = group.Where(c => seeds.Any(p => SectionGeometry.Contains(face, p, request.Tolerance) && SectionGeometry.Contains(c.Face, p, request.Tolerance))).ToArray();
                                var ids = members.SelectMany(c => c.Sources).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                                if (ids.Length == 0) { face.Dispose(); throw new SectionFailure("Union lost source membership.", reusable: false); }
                                merged.Add(new(face, ids, group[0].Style, members.SelectMany(c => c.Physical).Select(c => c.DuplicateCurve()).ToArray()));
                            }
                        }
                        finally { foreach (var curve in loops) curve.Dispose(); }
                    }
                    var area = merged.Skip(groupStart).Sum(c => c.Area);
                    var inputArea = group.Sum(c => c.Area);
                    if (area > inputArea + SectionGeometry.AreaError(inputArea, request.Tolerance) ||
                        area < group.Max(c => c.Area) - SectionGeometry.AreaError(inputArea, request.Tolerance))
                        throw new SectionFailure("Union area bounds failed.", reusable: false);
                    spent.AddRange(group);
                }
                catch (Exception ex) when (ex is SectionFailure || ex is ArgumentException || ex is InvalidOperationException)
                {
                    Services.ReuseScope.Caught(ex);
                    foreach (var candidate in merged.Skip(groupStart)) candidate.Dispose();
                    merged.RemoveRange(groupStart, merged.Count-groupStart);
                    merged.AddRange(group);
                    result.Diagnostics.Add(new(SectionPolicy.MembershipKey(group.SelectMany(c => c.Sources).Distinct().Order().ToArray()), SectionStatus.Crossing,
                        $"Style-compatible merge refused: {ex.Message}; this style group keeps its separate certified faces."));
                }
                finally { foreach (var curve in boundaries) curve.Dispose(); }
            }
            foreach (var candidate in spent) candidate.Dispose();
            return merged;
        }
        catch
        {
            foreach (var candidate in merged) candidate.Dispose();
            throw;
        }
    }

    internal const string OverlapRemark = "Info: overlapping incompatible fills retained separately in stable source order.";
    internal const string OverlapFailure = "Cannot classify incompatible fill overlap.";
    internal static bool IsOverlapDiagnostic(string message) => message.EndsWith(OverlapRemark, StringComparison.Ordinal) ||
        message.Contains(OverlapFailure, StringComparison.Ordinal);

    private static void ReportOverlaps(List<Candidate> candidates, SectionRequest request, SectionResult result)
    {
        Interlocked.Increment(ref _overlapPasses);
        // Regions whose bounds on the cut plane are more than tolerance apart cannot overlap.
        var toPlane = Transform.PlaneToPlane(request.Plane, Plane.WorldXY);
        var bounds = candidates.Select(c => c.Bounds(toPlane)).ToArray();
        for (var i = 0; i < candidates.Count; i++)
        for (var j = i + 1; j < candidates.Count; j++)
        {
            var a = candidates[i]; var b = candidates[j];
            if (bounds[i].Min.X > bounds[j].Max.X + request.Tolerance || bounds[j].Min.X > bounds[i].Max.X + request.Tolerance ||
                bounds[i].Min.Y > bounds[j].Max.Y + request.Tolerance || bounds[j].Min.Y > bounds[i].Max.Y + request.Tolerance) continue;
            if (SectionPolicy.Compatible(a.OverlapStyle ?? a.Style, b.OverlapStyle ?? b.Style)) continue;
            var aLoops = a.Boundary().Select(l => l.Curve).ToArray();
            var bLoops = b.Boundary().Select(l => l.Curve).ToArray();
            try
            {
                var overlap = false;
                using var arrangement = Curve.CreateBooleanRegions(aLoops.Concat(bLoops), request.Plane, false, request.Tolerance);
                if (arrangement is null) throw new SectionFailure(OverlapFailure, reusable: false);
                for (var cell = 0; cell < arrangement.RegionCount && !overlap; cell++)
                {
                    var loops = arrangement.RegionCurves(cell);
                    try
                    {
                        var faces = SectionGeometry.PlanarRegions(loops, request);
                        try
                        {
                            overlap = faces.Any(face => {
                                var p = SectionGeometry.Interior(face, request.Tolerance);
                                return SectionGeometry.Contains(a.Face, p, request.Tolerance) && SectionGeometry.Contains(b.Face, p, request.Tolerance);
                            });
                        }
                        finally { foreach (var face in faces) face.Dispose(); }
                    }
                    finally { foreach (var loop in loops) loop.Dispose(); }
                }
                if (overlap) result.Diagnostics.Add(new(SectionPolicy.MembershipKey(a.Sources.Concat(b.Sources)),
                    SectionStatus.Crossing, OverlapRemark));
            }
            catch (Exception ex) when (ex is SectionFailure || ex is ArgumentException || ex is InvalidOperationException)
            {
                Services.ReuseScope.Caught(ex);
                result.Diagnostics.Add(new(SectionPolicy.MembershipKey(a.Sources.Concat(b.Sources)), SectionStatus.Uncertain,
                    ex.Message == OverlapFailure ? ex.Message : OverlapFailure + " " + ex.Message));
            }
            finally { foreach (var c in aLoops.Concat(bLoops)) c.Dispose(); }
        }
    }

    private static SectionRegion OverlapRegion(Candidate candidate, string id)
    {
        var loops = candidate.Boundary();
        try { return new(id, loops, null, candidate.Sources, candidate.Style, SectionStatus.Crossing, candidate.Area, null); }
        catch { foreach (var loop in loops) loop.Dispose(); throw; }
    }
}
