using System.Diagnostics;
using M2DPlus.Rhino.Experimental.IntervalVisibility;
using M2DPlus.Rhino.Experimental.PipeVisibility;
using M2DPlus.Rhino.Experimental.Shared;
using M2DPlus.Core;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;
using M2DPlus.Rhino.Sections;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace M2DPlus.Rhino.Services;

public sealed record NativeSettings
{
    // NativeScheduler.Global on Windows; sized from RAM on hosts without workers (HostPlatform).
    internal NativeScheduler Scheduler { get; init; } = HostPlatform.Scheduler;
    internal bool IsWorker { get; init; }
    // Set only while holding the scheduler reservation for this batch. Zero refuses Raster and M2D+ before allocation.
    internal long MeshEngineBudgetBytes { get; init; }
    internal Action? MeshEngineStarting { get; init; }
    /// <summary>Who asks. M2D+ keeps one drawing of each view for each of them.</summary>
    internal Guid Component { get; init; }
    internal int AdmissionViewCount { get; init; }
    internal bool AdmissionMeshEngine { get; init; }
    /// <summary>In-process-only hosts (macOS): re-admits with live memory once the native slot is held, before any
    /// preparation, because a queued job may start long after its first check. Null on Windows.</summary>
    internal Func<string?>? AdmitInSlot { get; init; }
    /// <summary>M2D+ in Rhino's process (<see cref="DrawingExecution"/>): what the engine may count, asked once the native slot is held and
    /// again for each further view, because the drawings that are done stay in memory.
    /// A failure is then not dealt with here, by HLD or a coarser mesh: it leaves, and the caller hands the whole job on.</summary>
    internal Func<long>? InsideRhino { get; init; }
    // Internal research controls only; production always uses threaded HLD and scene bounds.
    internal bool MultipleThreads { get; init; } = true;
    internal BoundingBox? CameraBounds { get; init; }
    internal bool CullSources { get; init; } = true;
    internal Action<IReadOnlyList<VisibilityInput>>? ObserveNativeInputs { get; init; }
    internal Action<NativeHldOptions>? ObserveHldOptions { get; init; }
}
/// <summary>One line or point of a drawing. It alone owns its geometry, so several threads may each work on a piece of their own.</summary>
public sealed class DrawingPiece : IDisposable
{
    /// <summary>Only to be read. <see cref="CopyGeometry"/> gives a copy to keep or to change.</summary>
    internal GeometryBase Geometry { get; }
    internal GeometryBase? DepthGeometry { get; }
    internal bool FarCandidate { get; init; }
    internal SourceSection Source { get; }
    public bool Profile { get; internal set; }
    public double Intensity { get; internal set; } = 1;
    public DepthInterval Depths { get; internal set; }
    public string SourceLayer => Source.LayerPath;
    public double SourceWidth => Source.LayerWidth;
    public uint SourceColour => Source.LayerColour;
    private readonly int[] _path;
    public string SourceIdentity { get; }
    public int SourceItem { get; }
    public int[] SourcePath => (int[])_path.Clone();
    internal ReadOnlySpan<int> Path => _path;
    public LineClass Class { get; internal set; }
    /// <summary>The class the solve gave this piece, before any later quarantine to Unresolved. Presentation drops
    /// solved-hidden pieces when <c>hidden = off</c>, exactly as the solve used to.</summary>
    internal LineClass SolvedClass { get; }
    /// <summary>The bounds and then the content of the geometry. It puts the pieces of one source in order.</summary>
    internal string GeometricKey
    {
        get
        {
            var bounds = Geometry.GetBoundingBox(true);
            return FormattableString.Invariant($"{bounds.Min.X:R},{bounds.Min.Y:R},{bounds.Min.Z:R},{bounds.Max.X:R},{bounds.Max.Y:R},{bounds.Max.Z:R}/") +
                GeometryFingerprint.Compute(Geometry);
        }
    }
    internal DrawingPiece(GeometryBase geometry, PreparedLeaf source, LineClass classification, GeometryBase? depthGeometry = null, LineClass? solvedClass = null)
    {
        Geometry = geometry; DepthGeometry = depthGeometry; Source = source.Section; SourceItem = source.SourceItem; SolvedClass = solvedClass ?? classification;
        SourceIdentity = source.Identity; _path = (int[])source.Path.Clone(); Class = classification;
    }
    /// <summary>A part of another piece, in a placed drawing.</summary>
    internal DrawingPiece(DrawingPiece piece, GeometryBase geometry, GeometryBase depthGeometry, LineClass classification, SourceSection source, int sourceItem)
    {
        Geometry = geometry; DepthGeometry = depthGeometry; Source = source; SourceItem = sourceItem; SolvedClass = Class = classification;
        SourceIdentity = piece.SourceIdentity; _path = piece._path; Profile = piece.Profile;
    }
    public GeometryBase CopyGeometry()
    {
        var copy = Geometry.Duplicate();
        try { copy.EnsurePrivateCopy(); return copy; }
        catch { copy.Dispose(); throw; }
    }
    internal long EstimatedBytes => checked(2048 + (long)Geometry.MemoryEstimate() + (long)(DepthGeometry?.MemoryEstimate() ?? 0) +
        _path.LongLength * 4 + SourceIdentity.Length * 2L);
    public void Dispose() { Geometry.Dispose(); DepthGeometry?.Dispose(); }

    /// <summary>Puts pieces in the order of their paths, sources and content, whatever order an engine made them in.</summary>
    internal static void Sort(List<DrawingPiece> pieces)
    {
        // The top and the bottom edge of a body have the same bounds in plan: too many pieces need their content compared to do it one by one.
        var keyed = new (DrawingPiece Piece, string Key)[pieces.Count];
        DrawingPresentation.Each(keyed.Length, i => keyed[i] = (pieces[i], pieces[i].GeometricKey));
        Array.Sort(keyed, (a, b) =>
        {
            var result = NativeDrawing.CompareSources(a.Piece._path, a.Piece.SourceIdentity, b.Piece._path, b.Piece.SourceIdentity);
            if (result == 0) result = StringComparer.Ordinal.Compare(a.Key, b.Key);
            return result == 0 ? a.Piece.Class.CompareTo(b.Piece.Class) : result;
        });
        for (var i = 0; i < keyed.Length; i++) pieces[i] = keyed[i].Piece;
    }
}
public sealed class ViewDrawing : IDisposable
{
    internal List<DrawingPiece> Pieces { get; } = new();
    public IReadOnlyList<DrawingPiece> Items => Pieces.AsReadOnly();
    public string Name { get; internal init; } = "";
    public EffectiveSettings? Settings { get; internal set; }
    public M2DPlus.Core.Styling.LineWeightPreset Weights => new(Settings?.Scale ?? 100, Settings?.Weights ?? WeightMode.Auto);
    public string? Error { get; internal set; }
    public DrawingReuse Reuse { get; internal set; }
    public bool Reused { get; internal set; }
    public string Realization { get; internal set; } = "unspecified";
    public Rectangle3d Frame { get; internal set; }
    public QualityReport Report { get; internal set; } = new("Native HLD", 0, 0, new Dictionary<string, int>(), Array.Empty<string>(), false);
    public IReadOnlyList<string> Diagnostics => _diagnostics.AsReadOnly();
    public List<DrawingRegion> Regions { get; } = new();
    // Certified regions withheld from output by foreground occluders. Owned only by the raw realization;
    // retained so a compatibility-only restyle can refresh every raw overlap remark.
    internal List<DrawingRegion> OverlapOnlyRegions { get; } = new();
    internal readonly List<string> _diagnostics = new();
    public int HiddenPoints { get; internal set; }
    public int DuplicateSegments { get; internal set; }
    public int ProjectingSegments { get; internal set; }
    public int EmptyNativeSlots { get; internal set; }
    public int ZeroLengthNativeSegments { get; internal set; }
    public int ToleranceDroppedPieces { get; internal set; }
    public int SubToleranceSourceEdges { get; internal set; }
    public int SubToleranceBoundsGaps { get; internal set; }
    public int UncertainSectionComponents { get; internal set; }
    public string? ToleranceWarning => ToleranceDroppedPieces + SubToleranceSourceEdges + SubToleranceBoundsGaps + UncertainSectionComponents == 0 ? null :
        $"Detail may be lost or uncertain at tolerance {Tolerance:G6} document units: {ToleranceDroppedPieces} adapter tolerance drops; {SubToleranceSourceEdges} source edges at or below 2 x tolerance; {SubToleranceBoundsGaps} close source-bound gaps; {UncertainSectionComponents} uncertain section components. See Info; use a finer tolerance = override when needed.";
    public double Seconds { get; internal set; }
    /// <summary>The min visible threshold applied (document units; 0 = off), and what it ignored.</summary>
    public double MinVisible { get; internal set; }
    public int IgnoredObjects { get; internal set; }
    public int IgnoredPieces { get; internal set; }
    public string IgnoredSummary => MinVisible <= 0 ? "Ignored: off (min visible = off)." :
        FormattableString.Invariant($"Ignored (min visible {MinVisible:G6}): {IgnoredObjects} objects, {IgnoredPieces} pieces. Their lines are in the Ignored output; nothing is deleted.");
    public PhaseTimings Phases { get; } = new();
    // Number of distinct sources registered with HLD.
    public int FastNativeSources { get; internal set; }
    public bool RasterRan { get; internal set; }
    /// <summary>Actual raster pixel size in millimetres (captured host units).</summary>
    public double RasterPixel { get; internal set; }
    public int RasterTriangles { get; internal set; }
    public int RasterCandidates { get; internal set; }
    public long RasterEstimatedBytes { get; internal set; }
    /// <summary>The M2D+ engine drew this view. Read from the report, which already travels with the drawing.</summary>
    public bool IntervalRan => Report.Route.EndsWith(IntervalPolicy.Name, StringComparison.Ordinal);
    public string EngineSummary => IntervalRan ? $"Engine: {IntervalPolicy.Name}; curved faces approximated; visibility not certified" : RasterRan ? $"Engine: Raster (experimental); approximate, pixel {RasterPixel:G6} mm; visibility not certified" : Report.Route == "pipes (experimental)" ? "Engine: pipes (experimental); surface visibility; known junction errors" : NativeCalls == 0 ? Settings?.CutOnly == true
        ? "Engine: sections only; HLD not run" : "Engine: HLD not run"
        : $"Engine: Rhino HLD; {(MultipleThreads ? "multithreaded" : "single-threaded")}; visibility not certified";
    private string JointsDisclosure => Settings is { } settings && settings["joints"].AssignedBy != SettingSource.Default
        ? "Joints suppression removed; joints is ignored; Rhino HLD controls contact edges.\n" : "";
    public string Info => $"{Name}: {(Error ?? "finished")} · {(Reused ? "reused; current presentation timing below" : $"{Seconds:F3} s")}\n" +
        EngineSummary + "\n" + JointsDisclosure + (NativeCalls > 0 ? "Fresh HLD solves may change duplicate ownership/source attribution and Ignored results.\n" : "") +
        (Settings?.CutOnly == true ? "Cut only: projection beyond the cut skipped\n" : "") +
        $"{Report.Route}; HLD threading={(NativeCalls == 0 ? "not run" : MultipleThreads ? "multithreaded" : "single-threaded")}; tolerance={Tolerance:R}; validation: {Report.ValidationDomain}\n" +
        $"Visible={Pieces.Count(p => p.Class == LineClass.Visible)}, hidden={Pieces.Count(p => p.Class == LineClass.Hidden)}, unresolved={Report.UncertainCount}, hidden points={HiddenPoints}; " +
        $"invalid extraction={Report.InvalidExtractionCount}; duplicate={DuplicateSegments}; projecting={ProjectingSegments}; empty slots={EmptyNativeSlots}; zero length={ZeroLengthNativeSegments}; quarantined={Report.Quarantined}\n" +
        $"Tolerance counts: adapter tolerance drops={ToleranceDroppedPieces}; source edges at or below 2 x tolerance={SubToleranceSourceEdges}; close source-bound gaps={SubToleranceBoundsGaps}; uncertain section components={UncertainSectionComponents}. Native internal drops=unknown; risk counts are not measured native loss counts.\n" +
        $"Unsupported: {string.Join(", ", Report.UnsupportedByType.Select(p => $"{p.Key}={p.Value}"))}\n" +
        string.Join("; ", Report.Normalisation.Concat(Diagnostics)) +
        $"\nHLD: native candidates={NativeEdges}; native calls={NativeCalls}.\nPhases: {string.Join(", ", Phases.Seconds.Select(p => $"{p.Key}={p.Value:F4}s"))}\nCut regions={Regions.Count}, Hatch={Regions.Count(r => r.Region.Hatch is not null)}, Beyond={Pieces.Count(p => p.Class == LineClass.Beyond)}, Far clip={Pieces.Count(p => p.Class == LineClass.FarClip)}; weights={Weights.BandName}.\n{IgnoredSummary}";
    public int NativeEdges { get; internal set; }
    public int NativeCalls { get; internal set; }
    public int CurvedCandidateEdges { get; internal set; }
    public int NativeFragments { get; internal set; }
    internal int RoutingInvalid;
    internal bool RoutingQuarantine;
    internal bool MultipleThreads = true;
    internal double Tolerance;
    public void Dispose() { foreach (var item in Pieces) item.Dispose(); Pieces.Clear(); foreach (var region in Regions.Concat(OverlapOnlyRegions)) region.Region.Dispose(); Regions.Clear(); OverlapOnlyRegions.Clear(); }
}
public sealed class DrawingBatch : IDisposable
{
    private readonly List<ViewDrawing> _owned;
    public RequestIdentity Identity { get; }
    public IReadOnlyList<ViewDrawing> Views { get; }
    public bool Complete { get; }
    internal DrawingBatch(RequestIdentity identity, List<ViewDrawing> views) { Identity = identity; _owned = views; Views = views.AsReadOnly(); Complete = true; }
    internal void TransferTo(CompletedSetCache<ViewDrawing>.Transaction target, IReadOnlyList<int> slots, IReadOnlyList<long> bytes)
    { target.Adopt(slots, Views, bytes); _owned.Clear(); }
    public void Dispose() { foreach (var view in _owned) view.Dispose(); _owned.Clear(); }
}

/// <summary>Compute boundary: accepts only owned scenes and value requests; never resolves a document.</summary>
public static class NativeDrawing
{
    // Internal deterministic lifecycle instrumentation; never exposed through the product UI.
    internal static IProgress<double>? NativeProgress { get; set; }

    /// <summary>The view being drawn on this flow reports its user-facing step here (UX §5.2 status). Parallel managed
    /// work inherits it; there is no process-global view state.</summary>
    private static readonly AsyncLocal<StepStatus?> Steps = new();
    /// <summary>An engine phase started (PhaseTimings): report its step once when it changes.</summary>
    internal static void ReportPhase(string phase)
    {
        if (Steps.Value is { } steps && ViewSteps.Of(phase) is { } step) steps.Report(step, null);
    }
    /// <summary>Inner-phase progress of the current view (native HLD): <paramref name="done"/> of
    /// <paramref name="total"/> within <paramref name="step"/>. Safe from any thread; only whole-percent changes go out.</summary>
    internal static void ReportStep(string step, long done, long total)
    {
        if (Steps.Value is { } steps && total > 0) steps.Report(step, (double)done / total);
    }
    private sealed class StepProgress(StepStatus steps) : IProgress<double>
    {
        public void Report(double value) { NativeProgress?.Report(value); if (double.IsFinite(value)) steps.Report(ViewSteps.Native, value); }
    }
    /// <summary>Rhino's own HLD progress: the test hook, and the hidden-lines fraction of the current view.</summary>
    internal static IProgress<double>? HldProgress => Steps.Value is { } steps ? new StepProgress(steps) : NativeProgress;

    /// <summary>One view's step and that step's percentage. Reports go out only when the step or its whole percent
    /// changes, so native callbacks from many threads never flood the UI or a worker pipe.</summary>
    private sealed class StepStatus(Action<string, double?> sink)
    {
        private readonly object _gate = new();
        private volatile string? _step;
        private volatile int _percent = -1;
        internal void Report(string step, double? fraction)
        {
            var percent = fraction is double f ? (int)Math.Floor(Math.Clamp(f, 0, 1) * 100) : -1;
            if (ReferenceEquals(step, _step) && (fraction is null || percent == _percent)) return;
            lock (_gate)
            {
                if (step == _step && (fraction is null || percent == _percent)) return;
                // A new step starts without a percentage until its own work reports one.
                if (step != _step) _percent = -1;
                _step = step;
                if (fraction is null) { sink(step, null); return; }
                if (percent < _percent) return; // a step's percentage never goes back
                _percent = percent; sink(step, percent / 100d);
            }
        }
    }
    internal static Action? BeforeCompletion { get; set; }
    private static long _hldCalls;
    private static long _visibilitySolves;
    internal static long VisibilitySolves => Interlocked.Read(ref _visibilitySolves);
    public static long HldCalls => Interlocked.Read(ref _hldCalls);
    internal static Action? NativeStarting { get; set; }
    internal static void CountHld() { Interlocked.Increment(ref _hldCalls); NativeStarting?.Invoke(); }
    public static async Task<DrawingBatch> SolveAsync(LeaseEntry<PreparedScene>.Lease sceneLease, RequestIdentity identity,
        IReadOnlyList<ViewRequest> views, NativeSettings settings, CancellationToken token, IProgress<JobProgress>? progress = null)
    {
        using (sceneLease)
        {
            return await SolveBorrowedAsync(sceneLease.Value, identity, views, settings, token, progress).ConfigureAwait(false);
        }
    }
    internal static async Task<DrawingBatch> SolveBorrowedAsync(PreparedScene scene, RequestIdentity identity,
        IReadOnlyList<ViewRequest> views, NativeSettings settings, CancellationToken token, IProgress<JobProgress>? progress)
    {
            views = views.ToArray(); long reserved = 0;
            if (settings.InsideRhino is null)
            {
                var admissionCount = Math.Max(views.Count, settings.AdmissionViewCount);
                if (settings.IsWorker ? scene.Cost.Estimate(admissionCount) > settings.Scheduler.BudgetBytes : !HostPlatform.Admitted(scene.Cost, admissionCount, settings.Scheduler.BudgetBytes))
                    throw new InvalidOperationException($"{SceneCost.Refusal} (estimate {scene.Cost.Estimate(admissionCount):N0} bytes; {scene.Cost.BrepFaces} Brep faces; {scene.Cost.MeshTriangles} triangles; {views.Count} views).");
                var meshBytes = settings.AdmissionMeshEngine || views.Any(ProjectionRoute.UsesMeshes)
                    ? RasterPolicy.ProjectionReservation(scene.Cost, admissionCount, settings.Scheduler.BudgetBytes) : 0;
                settings = settings with { MeshEngineBudgetBytes = meshBytes };
                reserved = checked(scene.Cost.Estimate(admissionCount) + RasterPolicy.AdditionalReservation(scene.Cost, meshBytes));
            }
            return await settings.Scheduler.RunAsync(reserved, ct =>
            {
                var results = new List<ViewDrawing>();
                try
                {
                    if (settings.AdmitInSlot?.Invoke() is { } refusal) throw new InvalidOperationException(refusal);
                    void AskMemory() { if (settings.InsideRhino is { } budget) settings = settings with { MeshEngineBudgetBytes = budget() }; }
                    AskMemory();
                    // What M2D+ keeps is in the way of the other engines.
                    if (views.Any(v => !IntervalDrawing.IsFor(v))) scene.SectionVerdicts.ForgetDrawings();
                    double preparationSeconds = 0;
                    IReadOnlyList<PreparedLeaf> Prepare()
                    {
                        progress?.Report(new(JobPhase.Preparing, 0, scene.SourceCount));
                        var prepareTimer = Stopwatch.StartNew();
                        var leaves = scene.Prepare(ct, (done, total) => progress?.Report(new(JobPhase.Preparing, done, total)));
                        progress?.Report(new(JobPhase.Preparing, scene.SourceCount, scene.SourceCount));
                        preparationSeconds = prepareTimer.Elapsed.TotalSeconds;
                        return leaves;
                    }
                    // M2D+ reads the objects as they are. Every other engine needs its own copies, in place.
                    var prepared = views.All(IntervalDrawing.IsFor) ? null : Prepare();
                    var edgeCensus = new Dictionary<(double, string), int>(); // per drawing tolerance (overrides may differ per view) and source
                    for (var index = 0; index < views.Count; index++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (index > 0) AskMemory();
                        if (index > 0 && !IntervalDrawing.IsFor(views[index])) scene.SectionVerdicts.ForgetDrawings();
                        var name = views[index].Name; var at = index;
                        progress?.Report(new(JobPhase.Drawing, index, views.Count) { View = name });
                        Steps.Value = progress is null ? null : new StepStatus((step, fraction) => progress.Report(new(JobPhase.Drawing, at, views.Count) { View = name, Step = step, StepFraction = fraction }));
                        ViewDrawing drawing; IReadOnlyList<PreparedLeaf> drawn;
                        try
                        {
                            if (IntervalDrawing.Solve(scene, views[index], settings, ct, out var failure) is { } whole) { Interlocked.Increment(ref _visibilitySolves); results.Add(whole); continue; }
                            if (failure is not null) scene.SectionVerdicts.ForgetDrawings();
                            drawing = SolveView(scene, prepared ??= Prepare(), views[index], settings, ct, out drawn);
                            if (failure is not null)
                            {
                                drawing._diagnostics.Add(ProjectionRoute.Remark(IntervalPolicy.Label, failure));
                                if (!ProjectionRoute.ReusableRefusal(failure)) drawing.Reuse = DrawingReuse.NonReusable;
                            }
                        }
                        finally { Steps.Value = null; }
                        drawing.Phases.Add("normalisation", preparationSeconds / views.Count);
                        results.Add(drawing);
                        using var censusPhase = drawing.Phases.Start("tolerance census");
                        ToleranceDiagnostics.Apply(drawing, drawn, ToleranceDiagnostics.SourceEdgeCensus(drawn, drawing.Tolerance, edgeCensus, ct), ct);
                    }
                    BeforeCompletion?.Invoke();
                    ct.ThrowIfCancellationRequested(); progress?.Report(new(JobPhase.Complete, views.Count, views.Count));
                    return new DrawingBatch(identity, results);
                }
                catch { foreach (var result in results) result.Dispose(); throw; }
            }, token, ahead => progress?.Report(new(JobPhase.Queued, 0, views.Count) { Ahead = ahead })).ConfigureAwait(false);
    }
    private static ViewDrawing SolveView(PreparedScene scene, IReadOnlyList<PreparedLeaf> sources, ViewRequest view, NativeSettings settings, CancellationToken token,
        out IReadOnlyList<PreparedLeaf> drawn)
    {
        using var reuse = new ReuseScope();
        Interlocked.Increment(ref _visibilitySolves);
        var tolerance = view.Settings?.Tolerance ?? scene.Tolerance;
        view = ViewSourceCull.ResolveView(view, scene.Bounds, tolerance);
        var original = sources;
        var cullTimer = Stopwatch.StartNew();
        if (settings.CullSources)
        {
            ReportPhase("source culling");
            sources = ViewSourceCull.Filter(sources, view, scene.Bounds, tolerance, token);
        }
        // The detail census must not mention sources this view cannot draw: their edits leave its drawing reusable.
        drawn = settings.CullSources ? ViewSourceCull.Drawn(sources, view, scene.Bounds, tolerance) : sources;
        var cullSeconds = cullTimer.Elapsed.TotalSeconds;
        var meshTimer = Stopwatch.StartNew();
        using var meshCrop = new MeshViewCrop(sources, view, scene.Bounds, tolerance, token, settings.CullSources);
        var meshSeconds = meshTimer.Elapsed.TotalSeconds;
        sources = meshCrop.Sources;
        var admissionTimer = Stopwatch.StartNew();
        var pipeAdmission = view.Settings?.Visibility == VisibilityMode.Pipes
            ? PipeProjection.Admit(scene, sources, view, token) : null;
        var admissionSeconds = admissionTimer.Elapsed.TotalSeconds;
        var pipeReason = pipeAdmission?.Reason;
        var drawing = view.Settings?.Visibility == VisibilityMode.Pipes && pipeReason is null && view.Error is null && view.Settings.CutOnly == false
            ? PipeProjection.Solve(scene, pipeAdmission!.Sources, view, token, tolerance)
            : SolveFilteredView(scene, sources, view, settings, token, tolerance);
        if (drawing.Report.Route == "pipes (experimental)" && drawing.Error is { } pipeError)
        {
            // The experimental pipes engine failed on an admitted view: draw it with HLD and say so, never a blank view.
            drawing.Dispose();
            drawing = SolveFilteredView(scene, sources, view, settings, token, tolerance);
            drawing.Reuse = DrawingReuse.NonReusable;
            drawing._diagnostics.Add(pipeError + "; used Rhino HLD");
        }
        if (view.Settings?.Visibility == VisibilityMode.Pipes && pipeReason is not null && view.Settings.CutOnly == false)
            drawing._diagnostics.Add("pipes engine: " + pipeReason + "; used Rhino HLD");
        if (pipeAdmission is not null)
        { drawing.Phases.Add("pipe admission", admissionSeconds); drawing.Seconds += admissionSeconds; }
        if (settings.CullSources)
        {
            drawing.Phases.Add("source culling", cullSeconds);
            drawing.Seconds += cullSeconds;
            drawing._diagnostics.Add($"culled {original.Count - sources.Count} sources outside the view");
            drawing.Phases.Add("mesh face crop", meshSeconds);
            drawing.Seconds += meshSeconds;
            if (meshCrop.ReducedMeshes > 0)
                drawing._diagnostics.Add($"Mesh face crop: dropped {meshCrop.DroppedFaces} faces across {meshCrop.ReducedMeshes} meshes (XY only).");
        }
        drawing.Realization = settings.IsWorker ? "isolated worker" : "host process";
        if (!reuse.Reusable) drawing.Reuse = DrawingReuse.NonReusable;
        return drawing;
    }

    private static ViewDrawing SolveFilteredView(PreparedScene scene, IReadOnlyList<PreparedLeaf> sources,
        ViewRequest view, NativeSettings settings, CancellationToken token, double tolerance)
    {
        if (view.Cut is not null && view.Error is null) return SectionDrawing.Solve(scene, sources, view, settings, token,
            DrawingFrames.Resolve(view, scene.FrameBounds, scene.Bounds, tolerance));
        var result = new ViewDrawing { Reuse = DrawingReuse.Reusable, Name = view.Name, Settings = view.Settings, MultipleThreads = settings.MultipleThreads, Tolerance = tolerance };
        var timer = Stopwatch.StartNew();
        using var glass = new GlassGeometry(sources, view);
        var quarantine = false;
        try
        {
            if (view.Error is not null) { result.Error = view.Error; return result; }
            result.Frame = view.Resolve(scene.Bounds, tolerance);
            if (view.Settings?.CutOnly == true)
            { ReportPhase("sections"); result._diagnostics.Add(ViewNotices.CutOnlyEmpty); return result; }
            result._diagnostics.Add($"Admission: {scene.Cost.GeometryBytes} geometry bytes; {scene.Cost.BrepFaces} faces; {scene.Cost.MeshTriangles} triangles; {scene.SourceCount} sources.");
            ProjectionRoute.Solve(glass.Sources.Select(s => new VisibilityInput(s.Geometry, s)).ToArray(), result, view, settings, scene, token);
            quarantine |= result.RoutingQuarantine;
            if (view.Named is { Crop: true })
                foreach (var piece in result.Pieces.ToArray())
                {
                    using var geometry = piece.CopyGeometry();
                    result.Pieces.Remove(piece);
                    try
                    {
                        var source = sources.First(s => s.Identity == piece.SourceIdentity);
                        if (geometry is Curve curve)
                            foreach (var part in Crop(curve, result.Frame, tolerance))
                                result.Pieces.Add(new(part, source, piece.Class, (piece.DepthGeometry as Curve)?.Trim(part.Domain)) { Profile = piece.Profile });
                        else if (geometry is Point point && Inside(point.Location, result.Frame, tolerance))
                            result.Pieces.Add(new(point.Duplicate(), source, piece.Class, piece.DepthGeometry?.Duplicate()));
                    }
                    finally { piece.Dispose(); }
                }
            HldProjection.ApplyFailure(result, quarantine, [], tolerance, token);
        }
        catch (OperationCanceledException) { result.Reuse = DrawingReuse.NonReusable; result.Dispose(); throw; }
        catch (Exception ex) when (view.Settings?.Visibility.UsesMeshes() != true || ProjectionRoute.Handles(ex, settings))
        { result.Reuse = DrawingReuse.NonReusable; result.Dispose(); result.Error = ex.Message; }
        catch { result.Dispose(); throw; }
        finally
        {
            result._diagnostics.Add($"Compute: {HldProjection.Policy}; fingerprint={WorkerCodec.Fingerprint()}; processors={System.Environment.ProcessorCount}.");
            DrawingPiece.Sort(result.Pieces);
            result.Report = new(result.RasterRan ? "raster (experimental)" : "Rhino HLD", result.Items.Count(p => p.Class == LineClass.Unresolved), result.RoutingInvalid,
                scene.Unsupported, scene.Conversions, quarantine) { ValidationDomain = result.RasterRan ? "Raster approximate visibility; not certified" : "Rhino HLD; visibility not certified" };
            result.Seconds = timer.Elapsed.TotalSeconds;
        }
        return result;
    }

    internal static int CompareSources(ReadOnlySpan<int> path, string identity, ReadOnlySpan<int> otherPath, string other)
    { var order = path.SequenceCompareTo(otherPath); return order != 0 ? order : StringComparer.Ordinal.Compare(identity, other); }
    internal static bool Inside(Point3d p, Rectangle3d frame, double tolerance)
    {
        frame.Plane.ClosestParameter(p, out var x, out var y);
        return x >= frame.X.Min - tolerance && x <= frame.X.Max + tolerance && y >= frame.Y.Min - tolerance && y <= frame.Y.Max + tolerance;
    }
    internal static IEnumerable<Curve> Crop(Curve curve, Rectangle3d frame, double tolerance)
    {
        var parameters = new List<double> { curve.Domain.Min, curve.Domain.Max };
        var sides = new[] { new Plane(frame.Corner(0), frame.Plane.XAxis), new Plane(frame.Corner(2), frame.Plane.XAxis),
            new Plane(frame.Corner(0), frame.Plane.YAxis), new Plane(frame.Corner(2), frame.Plane.YAxis) };
        foreach (var side in sides)
        {
            using var intersections = global::Rhino.Geometry.Intersect.Intersection.CurvePlane(curve, side, tolerance);
            if (intersections is null) continue;
            foreach (var hit in intersections)
            { if (hit.IsOverlap) { parameters.Add(hit.OverlapA.Min); parameters.Add(hit.OverlapA.Max); } else parameters.Add(hit.ParameterA); }
        }
        var sorted = parameters.Distinct().Order().ToArray();
        for (var i = 1; i < sorted.Length; i++)
        {
            var interval = new Interval(sorted[i - 1], sorted[i]);
            if (!Inside(curve.PointAt(interval.Mid), frame, tolerance)) continue;
            var trimmed = CurveIntervals.Trim(curve, interval);
            if (trimmed is null && curve is LineCurve && curve.PointAt(interval.Min) == curve.PointAt(interval.Max)) continue;
            if (trimmed is null) throw new InvalidOperationException("Named-view crop failed; output suppressed.");
            yield return trimmed;
        }
    }
}
