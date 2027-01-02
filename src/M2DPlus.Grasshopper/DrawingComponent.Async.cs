using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using M2DPlus.Core;
using M2DPlus.Core.Output;
using M2DPlus.Rhino.Services;
using M2DPlus.Rhino.Sections;
using M2DPlus.Rhino.Views;
using M2DPlus.Grasshopper.UI;
using M2DPlus.Grasshopper.UI.Model;
using Rhino;
using Rhino.Geometry;
using Point = Rhino.Geometry.Point;

namespace M2DPlus.Grasshopper;

public sealed partial class DrawingComponent
{
    private readonly RequestGate _requests = new();
    private System.Windows.Forms.Timer? _timer;
    private DocumentWatch? _watch;
    private SceneCapture? _capture;
    private DrawingBatch? _drawing;
    /// <summary>Output-tree values and display colours captured on the host with the scene that <see cref="_drawing"/>
    /// was drawn from (presentation only; changing them never re-runs visibility).</summary>
    private TreeSources? _drawingSources;
    /// <summary>The output trees the job made for <see cref="_drawing"/>, until Grasshopper has them.</summary>
    private OutputTrees? _trees;
    /// <summary>A View item is text (a named view, clipping plane name or direction), so clipping planes may matter.</summary>
    private bool _textViews;
    /// <summary>SolveInstance calls, scene captures and republished drawings, for the re-run and capture-count tests.</summary>
    private int _solveCount, _captureCount, _restoreCount;
    /// <summary>What a run draws from, without bake-time keys (UX §8.1): inputs, views, Settings text, menu and view-object
    /// rows, Depth, Target, Source, units and tolerance. The published drawing keeps the key it was drawn with.</summary>
    private string? _runKey, _drawingRunKey;
    private long _drawingGeneration;
    /// <summary>The successful drawing taken down by the last expiry. If the next run's key and the document are unchanged (only
    /// <c>bake</c> changed), it is published again as it is: no visibility solve and no presentation.</summary>
    private sealed record Parked(DrawingBatch Batch, TreeSources Sources, string RunKey, long Generation);
    private Parked? _parked;
    /// <summary>The captured scene, kept across runs (owner feedback on beta.1): a Settings, Depth, Target, Source, menu or
    /// view-object change re-solves from it, and only a change to what it read (the capture key, or a scene change in the
    /// document) reads the objects again. The component holds one lease; each job gets its own share.</summary>
    private LeaseEntry<PreparedScene>.Lease? _scene;
    private string? _sceneKey, _captureKey;
    private long _sceneGeneration, _captureGeneration;
    private TreeSources? _sceneSources;
    private string _sceneInfo = "";
    private string? _sceneDropped;
    private Task<LeaseEntry<PreparedScene>.Lease>? _accepting;
    private TreeSources? _acceptingSources;
    // Progress (UX §5.2): the latest report, the job's stage model and clock, first-seen stage times and the result.
    private JobProgressModel? _model;
    private readonly System.Diagnostics.Stopwatch _jobClock = new();
    private ProgressState _state;
    private StatusLine? _status;
    private readonly double?[] _stageSeen = new double?[5]; // loading, waiting, preparing, drawing, output (s since start)
    private double _loadingEnd, _uiSeconds;
    private int _readCount;
    private bool _reused;
    private string? _historyKey;
    private readonly Dictionary<string, StageTimes> _history = new(StringComparer.Ordinal);
    private int _debounce = StageTimes.LongestDebounce;
    private string _timing = "";
    private GeometryInputKind _inputKind = GeometryInputKind.Document;
    private sealed record TreeSources(GeometryInputKind Kind, IReadOnlyDictionary<string, SourceGroupInfo> Groups, IReadOnlyDictionary<string, uint> Colours);
    private readonly DrawingCache _drawingCache = new();
    private Plane[] _targets = Array.Empty<Plane>();
    private Plane[] _sources = Array.Empty<Plane>();
    private List<CaptureInput>? _inputs;
    private ViewRequest[] _views = Array.Empty<ViewRequest>();
    private NativeSettings _settings = new();
    private readonly List<(GH_RuntimeMessageLevel Level, string Text)> _settingsWarnings = new();
    // Settings resolution inputs captured on the host in SolveDrawing, resolved after capture (scene depth known).
    private UiContext _context = UiContext.Empty;
    private string[] _effective = Array.Empty<string>();
    private HashSet<Guid> _excluded = new();
    private double _tolerance = .001;
    private long _epoch;
    private bool _internalRefresh;
    private bool _removed;
    private bool _started;
    private string? _error;

    private JobProgress? _progress;
    private readonly object _progressSync = new();
    private readonly object _completionSync = new();
    private sealed record Completion(RequestIdentity Identity, long Epoch, long DocumentGeneration, DrawingBatch? Batch, OutputTrees? Trees, string? Error, TreeSources Sources,
        string? RunKey);
    private Completion? _completion;
    private Task? _running; // the latest job; it reports through the mailbox above, tests wait for it

    // Model Object/View values are host-only GH adapters; compute never sees a GH wrapper.
    private static object? Value(IGH_Goo? goo)
    {
        if (goo is IGH_GeometricGoo { IsReferencedGeometry: true } reference && reference.ReferenceID != Guid.Empty) return reference.ReferenceID;
        var value = goo?.ScriptVariable();
        if (value is global::Grasshopper.Rhinoceros.Model.ModelObject model)
        {
            GeometryBase geometry = null!;
            if (model.Id is { } id && RhinoDoc.ActiveDoc?.Objects.FindId(id) is not null) return id;
            if (model.CastTo(out geometry)) return geometry;
        }
        if (value is global::Grasshopper.Rhinoceros.Display.ModelView view) return view.ToViewportInfo();
        return value;
    }
    private void SolveDrawing(IGH_DataAccess da)
    {
        _solveCount++;
        var uiSince = System.Diagnostics.Stopwatch.GetTimestamp();
        try { SolveDrawingCore(da); }
        finally { _uiSeconds += System.Diagnostics.Stopwatch.GetElapsedTime(uiSince).TotalSeconds; }
    }
    private void SolveDrawingCore(IGH_DataAccess da)
    {
        foreach (var (level, text) in Ui.Notes) AddRuntimeMessage(level, text);
        if (_drawing is not null) { Emit(da, _drawing, _drawingSources!); return; }
        if (_error is not null) { Message = "Error"; AddRuntimeMessage(GH_RuntimeMessageLevel.Error, _error); return; }
        var inputViews = new List<IGH_Goo>();
        if (!da.GetDataList(1, inputViews) || inputViews.Count == 0) { Message = "Pick a view"; return; }
        if (_started) return;
        if (inputViews.All(v => v is null)) ClearPreviews(); // nulls count as data, but no view is left
        if (!Ui.ShouldStart()) { Message = "Paused · out of date"; return; }
        ClearPreviews(); // a refused input below must not keep the previous views' frames
        // Resolve once on the host thread. No worker ever reads ActiveDoc.
        var document = RhinoDoc.ActiveDoc;
        if (document is null) { Message = "Error"; AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "No Rhino document is open."); return; }
        if (_watch is null || _watch.DocumentSerial != document.RuntimeSerialNumber)
        {
            DetachWatch(); _watch = new(document); _watch.Changed += DocumentChanged; _watch.ViewsChanged += ViewsChanged;
        }
        _tolerance = document.ModelAbsoluteTolerance;
        // Not-yet-converted frame surfaces face the model; their scene bounds exclude every referenced view object.
        var referenced = inputViews.Select(ViewObjects.IdOf).OfType<Guid>().ToArray();
        BoundingBox? frameScene = referenced.Any(id => document.Objects.FindId(id) is { } o && !ViewBoxes.IsViewBox(o) && o is not global::Rhino.DocObjects.ClippingPlaneObject)
            ? ViewBoxes.SceneBounds(document, referenced) : null;
        var values = inputViews.Select(Value).ToArray();
        _views = values.Select(v => ViewRequest.Parse(v, document, frameScene)).ToArray();
        _excluded = _views.Where(v => v.ObjectId != Guid.Empty && v.Kind != ViewSourceKind.ClippingPlane).Select(v => v.ObjectId).ToHashSet();
        _textViews = values.Any(v => v is string); // also one in a wrapper
        da.GetDataTree(0, out GH_Structure<IGH_Goo> geometry);
        _inputs = null;
        if (geometry is not null && geometry.DataCount > 0)
        {
            _inputs = new();
            for (var branch = 0; branch < geometry.PathCount; branch++)
                for (var index = 0; index < geometry.Branches[branch].Count; index++)
                {
                    var value = Value(geometry.Branches[branch][index]);
                    _inputs.Add(new(value ?? "Null input", geometry.Paths[branch].Indices,
                        $"input/{geometry.Paths[branch]}/{index}/{(value is Guid objectId ? objectId.ToString() : "local")}") { SourceItem = index });
                }
        }
        // What a capture would read (UX §5.1a): equal keys and no scene change reuse the captured scene.
        _captureKey = SceneCapture.InputKey(document, _inputs, _excluded);
        _historyKey = null;
        // tree = auto (UX §1.3): ids and layer names select Rhino objects; anything else is Grasshopper geometry.
        _inputKind = OutputTree.Classify(_inputs is null, (_inputs ?? []).Select(i => i.Value is Guid or string));
        var targets = new List<Plane>(); da.GetDataList(2, targets); _targets = targets.ToArray();
        if (_targets.Length != 0 && _targets.Length != 1 && _targets.Length != _views.Length)
        { _error = "Give 1 target, or one per view"; AddRuntimeMessage(GH_RuntimeMessageLevel.Error, _error); return; }
        var sources = new List<Plane>();
        if (Params.Input.Count > ComponentInputs.Source) da.GetDataList(ComponentInputs.Source, sources);
        _sources = sources.ToArray();
        if (_sources.Length != 0 && _sources.Length != 1 && _sources.Length != _views.Length)
        { _error = "Give 1 source, or one per view"; AddRuntimeMessage(GH_RuntimeMessageLevel.Error, _error); return; }
        _settingsWarnings.Clear(); _settings = new();
        if (_sources.Length > 0 && _targets.Length == 0)
            _settingsWarnings.Add((GH_RuntimeMessageLevel.Remark, "Source is given without Target; the drawing stays in place."));
        da.GetDataTree(3, out GH_Structure<GH_String> settings);
        var branches = new List<IReadOnlyList<string>>();
        if (settings is not null)
            foreach (var path in settings.Paths.OrderBy(p => p))
            {
                // multiplethreads is a host diagnostic switch, not a UX setting: read it here and keep it from Core.
                var lines = new List<string>();
                foreach (var item in settings[path])
                    foreach (var line in (item?.Value ?? "").Replace("\r\n", "\n").Split('\n'))
                    {
                        var parts = line.Split('=', 2);
                        if (parts.Length == 2 && parts[0].Trim().Equals("multiplethreads", StringComparison.OrdinalIgnoreCase))
                            _settings = new();
                        else lines.Add(line);
                    }
                branches.Add(lines);
            }
        var depth = new List<GH_String>();
        if (Params.Input.Count > 4) da.GetDataList(4, depth);
        var rows = new Dictionary<string, SettingsRow>(StringComparer.Ordinal);
        var contexts = new List<ViewSettingsContext>();
        for (var i = 0; i < _views.Length; i++)
        {
            var view = _views[i];
            var identity = view.ObjectId != Guid.Empty ? DrawingUi.Identity(view.ObjectId)
                : inputViews[i] is GH_String text ? "text:" + text.Value.Trim().ToLowerInvariant() : $"index:{i}";
            if (view.ObjectId != Guid.Empty && document.Objects.FindId(view.ObjectId) is { } obj)
            {
                rows[identity] = ViewBoxes.ReadRow(obj.Attributes);
                // m2d.color only colours the view box's front face in Rhino; a bad value falls back to by type.
                if (M2DPlus.Core.Views.ViewBoxFill.Validate(obj.Attributes.GetUserString(ViewBoxes.ColorKey), view.Name) is { } colour)
                    _settingsWarnings.Add((GH_RuntimeMessageLevel.Remark, colour));
            }
            contexts.Add(new(identity, view.Name, view.Kind, view.Cut is not null, 0, _tolerance,
                view.Kind is ViewSourceKind.Box or ViewSourceKind.ClippingPlane ? view.Cut?.SourceDepth : null));
            if (view.Note is { } note) _settingsWarnings.Add((GH_RuntimeMessageLevel.Remark, note));
        }
        _context = new UiContext(contexts, branches, DrawingUi.Units(document)) { ViewRows = rows, Depth = depth.Select(d => d?.Value).ToArray(), DocumentTolerance = _tolerance };
        Ui.Context = () => _context;
        // Only retained volumes key capture reuse: style, placement and hidden changes still reuse the scene.
        _captureKey += "|scope=" + SceneCapture.ScopeKey(ScopeViews(BoundingBox.Empty), _tolerance);
        Previews(BoundingBox.Empty);
        // The progress weights of the next run come from this one when the inputs, views and settings are the same.
        _historyKey = _captureKey + "|" + string.Join("|", _views.Select(v => v.Revision)) + "|" + string.Join("\n", branches.Select(Settings.RunText)) +
            "|" + string.Join(",", depth.Select(d => d?.Value)) + "|" + Settings.RunText(Ui.State.Menu) + "|" + string.Join(",", _targets) + "|" + string.Join(",", _sources);
        const char Unit = '\u001f';
        _runKey = string.Join(Unit, [_captureKey ?? "", string.Join(Unit, _views.Select(v => v.Revision)),
            string.Join(Unit, branches.Select(Settings.RunText)), string.Join(Unit, depth.Select(d => d?.Value)), Settings.RunText(Ui.State.Menu),
            string.Join(Unit, rows.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Key + "=" + Settings.RunText(r.Value))),
            string.Join(Unit, _targets.Select(PlaneRevision)), string.Join(Unit, _sources.Select(PlaneRevision)),
            _settings.ToString(), _context.Units.ToString(), _tolerance.ToString("R", System.Globalization.CultureInfo.InvariantCulture)]);
        var engines = new SettingsPresentation(Ui.State, _context).Resolution?.Views.Select(v => v.Visibility).ToHashSet() ?? [];
        void AddIdentity(string identity) { _runKey += Unit + identity; _historyKey += "|" + identity; }
        if (engines.Contains(VisibilityMode.Raster)) AddIdentity(M2DPlus.Rhino.Experimental.RasterVisibility.RasterEngineIdentity.Value);
        if (engines.Contains(VisibilityMode.Interval)) AddIdentity(M2DPlus.Rhino.Experimental.IntervalVisibility.IntervalEngineIdentity.Value);
        _started = true; _uiSeconds = 0; _jobClock.Restart(); Array.Clear(_stageSeen); _reused = false; _loadingEnd = 0;
        _model = null; _state = default; _status = new("Starting…"); Message = _status.Full;
        var wait = _parked is null ? _debounce : 0;
        _timer ??= CreateTimer(); _timer.Interval = Math.Max(1, wait); _timer.Start();
        if (wait == 0) Wake(_epoch);
    }
    /// <summary>Goes on as soon as the UI thread is free. Windows brings a timer up to 16 ms late; here it is for waits that are meant, and for
    /// letting the window react between two slices. Through Eto, because RhinoApp.InvokeOnUiThread stays on this thread when Rhino has no window.</summary>
    /// <param name="epoch">Of the work that goes on. A change since then has its own wait.</param>
    private void Wake(long epoch) =>
        Eto.Forms.Application.Instance?.AsyncInvoke(() => { if (epoch == _epoch && _timer is { Enabled: true }) CaptureTick(null, EventArgs.Empty); });
    private System.Windows.Forms.Timer CreateTimer()
    {
        var timer = new System.Windows.Forms.Timer(); timer.Tick += CaptureTick; return timer;
    }
    // Keep placement edits smaller than Rhino's display precision distinct when deciding whether to restore a parked drawing.
    private static string PlaneRevision(Plane plane) => new NamedFrame(plane, new(0, 1), new(0, 1)).Revision;
    private void CaptureTick(object? sender, EventArgs args)
    {
        var uiSince = System.Diagnostics.Stopwatch.GetTimestamp();
        try { CaptureTickCore(uiSince); }
        finally { _uiSeconds += System.Diagnostics.Stopwatch.GetElapsedTime(uiSince).TotalSeconds; }
    }
    private void CaptureTickCore(long began)
    {
        if (_removed || _watch is null || _watch.IsClosed) { _drawingCache.Clear(); Invalidate(); return; }
        try
        {
            Completion? completed;
            lock (_completionSync) { completed = _completion; _completion = null; }
            if (completed is not null)
            {
                _watch.VerifyHostState();
                if (completed.Epoch != _epoch || _watch.IsClosed || _watch.Generation != completed.DocumentGeneration)
                { Discard(completed.Batch); return; }
                if (completed.Batch is { } batch && _requests.TryPublish(completed.Identity, batch.Complete, () =>
                    { _drawing = batch; _trees = completed.Trees; _drawingSources = completed.Sources; _drawingRunKey = completed.RunKey; _drawingGeneration = completed.DocumentGeneration; }))
                { Finish(); _timer?.Stop(); Refresh(true); return; }
                Discard(completed.Batch);
                if (_requests.IsCurrent(completed.Identity)) { _timer?.Stop(); _error = completed.Error ?? "Cancelled"; Refresh(true); }
                return;
            }
            if (_accepting is { } accepting)
            {
                if (!accepting.IsCompleted) { Status(new(JobPhase.Reading, _readCount, _readCount)); return; }
                _accepting = null;
                var captured = accepting.GetAwaiter().GetResult(); // rethrows a background failure
                if (_watch.Generation != _captureGeneration) { captured.Dispose(); throw new OperationCanceledException("The document changed while reading it."); }
                DropScene();
                _scene = captured; _sceneKey = _captureKey; _sceneGeneration = _captureGeneration; _sceneSources = _acceptingSources;
                _loadingEnd = _jobClock.Elapsed.TotalSeconds;
                StartJob();
                return;
            }
            if (_capture is null && _model is not null)
            {
                lock (_progressSync) if (_progress is { } progress) Status(progress);
                return;
            }
            if (_capture is null)
            {
                // Headless documents raise no events: compare now, before deciding whether the scene can be reused. A closed
                // one goes through the same clean-up as a close event.
                _watch.VerifyHostState();
                if (!_started) return;
                var document = RhinoDoc.FromRuntimeSerialNumber(_watch.DocumentSerial);
                if (document is null) { Invalidate(); return; }
                var reuse = _scene is not null && _sceneKey == _captureKey && _sceneGeneration == _watch.Generation;
                // One stage model per job, weighted by the previous run of the same inputs when there was one.
                _model = new JobProgressModel(_historyKey is null ? null : _history.GetValueOrDefault(_historyKey), loading: !reuse);
                if (reuse)
                {
                    _reused = true;
                    _watch.Scope?.SetViews(_views.Select(v => v.ObjectId), _textViews);
                    if (!Restore()) StartJob();
                    return;
                }
                DisposeParked();
                DropScene();
                // What the drawing reads, so the watch re-runs only for changes to it (UX §5.1).
                var scope = new WatchScope(_inputs is null ? M2DPlus.Core.Watch.WatchMode.Document : M2DPlus.Core.Watch.WatchMode.Referenced,
                    _inputs?.Select(i => i.Value).OfType<string>(), _views.Select(v => v.ObjectId), _textViews);
                Seen(JobPhase.Reading);
                _capture = new(document, _watch, _inputs, excluded: _excluded, scope: scope, scopeViews: ScopeViews);
                _captureGeneration = _watch.Generation; _captureCount++;
                _timer!.Interval = 1;
            }
            // 40 ms for each turn, the listing included: enough to read a known scene again in one, and the window still reacts while a new one is read.
            var done = _capture.Step(TimeSpan.FromMilliseconds(Math.Max(1, 40 - System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds)));
            Status(new(JobPhase.Reading, _capture.CapturedCount, _capture.CapturedCount + _capture.PendingCount) { Step = _capture.CaptureStep });
            if (!done) return;
            _acceptingSources = new TreeSources(_inputKind, _capture.Groups, _capture.Colours);
            _sceneDropped = _capture.DroppedSummary; _readCount = _capture.CapturedCount;
            var profile = string.Join(", ", _capture.Profile.Where(p => p.Milliseconds >= .5)
                .Select(p => $"{p.Phase} {p.Milliseconds:F0} ms{(SceneCapture.OnHostThread(p.Phase) ? "" : " (background)")}"));
            var scoped = _capture.Scoped ? $"excluded {_capture.ScopedOutCount:N0} object{(_capture.ScopedOutCount == 1 ? "" : "s")} outside the view boxes before capture. " : "";
            _sceneInfo = $"{scoped}Objects read: {_capture.CapturedCount:N0} in {_capture.Slices} slices, longest {_capture.MaximumSliceMilliseconds:F0} ms; {profile}.";
            _accepting = _capture.AcceptAsync();
            _capture.Dispose(); _capture = null; _inputs = null;
            _timer!.Interval = 15;
            var epoch = _epoch; _accepting.ContinueWith(_ => Wake(epoch), TaskScheduler.Default);
        }
        catch (OperationCanceledException) { Invalidate(); Refresh(false); }
        catch (Exception ex) { _timer?.Stop(); _capture?.Dispose(); _capture = null; _error = ex.Message; Refresh(true); }
    }

    /// <summary>Starts the drawing job from the retained scene (a new share of its lease).</summary>
    private void StartJob()
    {
        var scene = _scene!.Share();
        ResolveSettings(scene.Value.Bounds);
        var request = _requests.Begin(scene.Value.Revision, string.Join("|", _views.Select(v => v.Revision)), _settings.ToString());
        var epoch = _epoch; var documentGeneration = _watch!.Generation;
        lock (_progressSync) _progress = new(JobPhase.Preparing, 0, 0);
        Status(new(JobPhase.Preparing, 0, 0));
        _timer!.Interval = 100;
        _running = RunDrawing(scene, request.Identity, request.Token, epoch, documentGeneration, _views, _settings, _sceneSources!, _runKey);
    }

    /// <summary>Only bake-time keys changed (UX §8.1): the parked drawing was drawn from the same scene, views, inputs and
    /// settings, so it is published again as it is. Settings are resolved again for Info and the next bake.</summary>
    private bool Restore()
    {
        if (_parked is not { } parked) return false;
        _parked = null;
        if (_runKey is null || parked.RunKey != _runKey || parked.Generation != _watch!.Generation || _scene is null)
        { Discard(parked.Batch); return false; }
        ResolveSettings(_scene.Value.Bounds);
        _drawing = parked.Batch; _drawingSources = parked.Sources; _drawingRunKey = parked.RunKey; _drawingGeneration = parked.Generation;
        _restoreCount++; _model = null; _status = null; _state = default; _timer?.Stop();
        Refresh(true);
        return true;
    }

    /// <summary>Folds a report into the stage model and the status line. UI thread only; never redraws Rhino's viewports
    /// (the canvas footer repaints itself at most every 100 ms while a job runs).</summary>
    private void Status(JobProgress progress)
    {
        Seen(progress.Phase);
        _model ??= new JobProgressModel(null);
        _state = _model.Update(progress, _jobClock.Elapsed.TotalSeconds);
        _status = StatusText.Of(progress, _state.RemainingSeconds);
        if (Message != _status.Full) Message = _status.Full;
    }

    /// <summary>Notes when a stage begins. The job calls it from its own thread, because the timer would see a stage late or never.</summary>
    private void Seen(JobPhase phase)
    {
        var stage = phase switch { JobPhase.Reading => 0, JobPhase.Queued => 1, JobPhase.Preparing => 2, JobPhase.Drawing => 3, JobPhase.Output or JobPhase.Complete => 4, _ => -1 };
        if (stage >= 0) lock (_progressSync) _stageSeen[stage] ??= _jobClock.Elapsed.TotalSeconds;
    }

    /// <summary>Stage times of the finished job: Info's timing line and the next run's progress weights.</summary>
    private void Finish()
    {
        var total = _jobClock.Elapsed.TotalSeconds;
        double At(int i, double fallback) => _stageSeen[i] ?? fallback;
        var output = At(4, total); var drawing = At(3, output); var preparing = At(2, drawing); var waiting = At(1, preparing);
        var loading = _reused ? 0 : Math.Max(0, _loadingEnd - At(0, 0));
        var times = new StageTimes(loading, Math.Max(0, drawing - preparing), Math.Max(0, output - drawing), Math.Max(0, total - output));
        if (_historyKey is not null)
        {
            if (_history.Count > 16) _history.Clear();
            _history[_historyKey] = times;
        }
        // Presenting kept views again is quick, which says nothing about the next drawing.
        if (_drawing!.Views.Any(v => !v.Reused)) _debounce = times.Debounce;
        var wait = Math.Max(0, preparing - waiting);
        _timing = $"Timing: loading {(_reused ? "skipped (objects reused)" : $"{loading:F2} s")} · " +
            (wait >= .01 ? $"waiting {wait:F2} s · " : "") +
            $"preparing {times.Preparing:F2} s · drawing {times.Drawing:F2} s · output {times.Output:F2} s · total {total:F2} s; " +
            $"UI thread busy {_uiSeconds:F2} s.";
    }

    private IReadOnlyList<ViewRequest> ScopeViews(BoundingBox bounds)
    {
        var resolution = ResolveViewSettings(bounds);
        return _views.Select((v, i) => v with { Settings = resolution.Views[i] }).ToArray();
    }

    private SettingsResolution ResolveViewSettings(BoundingBox bounds)
    {
        var editor = Ui.State.ToEditorSettings(_context.ViewRows);
        return ViewSettingsResolution.Resolve(bounds, _views, _context.Views, _context.InputBranches,
            _context.Units, editor, _context.Depth);
    }

    /// <summary>Resolve every key on the host; the engine receives immutable values only.</summary>
    private void ResolveSettings(BoundingBox bounds)
    {
        var resolution = ResolveViewSettings(bounds);
        foreach (var diagnostic in resolution.Diagnostics)
        {
            var where = diagnostic.ViewIndex is int v && v < _views.Length ? $"{_views[v].Name}: " : "";
            var level = diagnostic.Severity switch { DiagnosticSeverity.Error => GH_RuntimeMessageLevel.Error,
                DiagnosticSeverity.Warning => GH_RuntimeMessageLevel.Warning, _ => GH_RuntimeMessageLevel.Remark };
            _settingsWarnings.Add((level, where + diagnostic.Message));
        }
        _effective = resolution.Views.Select(s => s.Describe()).ToArray();
        for (var i = 0; i < _views.Length; i++) _views[i] = _views[i] with { Settings = resolution.Views[i] };
        Previews(bounds);
    }

    /// <summary>Keeps the view's name across step reports that don't repeat it.</summary>
    private static JobProgress MergeProgress(JobProgress? previous, JobProgress next) =>
        next.View is null && previous is { } p && p.Phase == next.Phase && p.Done == next.Done && next.Phase == JobPhase.Drawing ? next with { View = p.View } : next;
    private sealed class ProgressSink(Action<JobProgress> report) : IProgress<JobProgress>
    { public void Report(JobProgress value) => report(value); }
    private async Task RunDrawing(LeaseEntry<PreparedScene>.Lease scene, RequestIdentity identity, CancellationToken token,
        long epoch, long documentGeneration, ViewRequest[] views, NativeSettings settings, TreeSources sources, string? runKey)
    {
        DrawingBatch? batch = null; OutputTrees? trees = null;
        string? error = null;
        try
        {
            batch = await _drawingCache.SolveAsync(scene, identity, views, settings, _targets, token,
                new ProgressSink(p => _requests.TryUpdate(identity, () => { Seen(p.Phase); lock (_progressSync) _progress = MergeProgress(_progress, p); })), _sources).ConfigureAwait(false);
            trees = new(batch, sources);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { error = ex.Message; batch?.Dispose(); batch = null; }
        // The UI thread empties this mailbox.
        lock (_completionSync)
        {
            if (epoch != Interlocked.Read(ref _epoch)) { batch?.Dispose(); return; }
            _completion?.Batch?.Dispose();
            _completion = new(identity, epoch, documentGeneration, batch, trees, error, sources, runKey);
        }
        Wake(epoch); // The timer, there for the progress, looks only ten times a second.
    }
    /// <summary>A drawing as Grasshopper gets it: copies of its lines, regions and hatches in their trees. The job makes them,
    /// so the UI thread only hands them over. They hold no document data, so any thread may make them.</summary>
    private sealed class OutputTrees
    {
        internal readonly GH_Structure<IGH_GeometricGoo> Visible = new();
        internal readonly GH_Structure<GH_Curve> Hidden = new(), Beyond = new(), FarClip = new(), Cut = new(), Unresolved = new(), Ignored = new();
        internal readonly GH_Structure<GH_Hatch> Hatch = new();
        internal readonly GH_Structure<GH_Rectangle> Frames = new();
        internal readonly GH_Structure<GH_String> Keys = new();

        internal OutputTrees(DrawingBatch batch, TreeSources sources)
        {
            for (var index = 0; index < batch.Views.Count; index++)
            {
                var view = batch.Views[index]; if (view.Error is not null) continue;
                using var phase = view.Phases.Start("GH publication");
                // Grouping is presentation over host-captured values: changing tree never re-runs visibility (UX §1.3).
                var layout = new OutputTreeLayout(OutputTree.Effective(view.Settings?.Tree ?? OutputTreeMode.Auto, sources.Kind), sources.Groups);
                GH_Path Group(IEnumerable<int> group) => new(new[] { index }.Concat(group).ToArray());
                Frames.Append(new(view.Frame), new(index));
                Lines(view.Pieces, source => Group(layout.Line(source)));
                foreach (var entry in view.Regions)
                {
                    // {view; group; region}: a merged region takes the lowest group that took part (UX §1.3).
                    var path = Group(layout.Region(entry.Region.SourceIds));
                    foreach (var loop in entry.Region.Loops) Cut.Append(new(loop.Curve), path);
                    if (entry.Region.Hatch is { } fill)
                    {
                        using var pattern = SectionHatches.CreatePattern(entry.Region.Style.Pattern ?? new M2DPlus.Core.Sections.PatternDefinition("Solid", true, Array.Empty<M2DPlus.Core.Sections.PatternLine>()));
                        var copy = (Hatch)fill.Duplicate();
                        copy.SetUserString("M2D.SectionStyle", System.Text.Json.JsonSerializer.Serialize(entry.Region.Style));
                        Hatch.Append(new GH_Hatch(copy, new global::Grasshopper.Rhinoceros.Drafting.ModelHatchPattern(pattern)), path);
                    }
                    else Hatch.Append(null!, path);
                }
                foreach (var group in layout.Keys) Keys.Append(new(group.Key), Group(group.Path));
            }
        }

        private void Lines(List<DrawingPiece> pieces, Func<string, GH_Path> branch)
        {
            // Setting Value keeps the copy; the constructor that takes a curve copies it again.
            var copies = new IGH_GeometricGoo?[pieces.Count];
            DrawingPresentation.Each(copies.Length, i => copies[i] = pieces[i].Geometry switch
            {
                Curve => new GH_Curve { Value = (Curve)pieces[i].CopyGeometry() },
                Point point when pieces[i].Class is LineClass.Visible or LineClass.Profile => new GH_Point(point.Location),
                _ => null,
            });
            string? source = null; GH_Path path = null!;
            for (var i = 0; i < copies.Length; i++)
            {
                if (copies[i] is not { } copy) continue;
                if (pieces[i].SourceIdentity != source) path = branch(source = pieces[i].SourceIdentity); // the pieces of one source follow each other
                if (pieces[i].Class is LineClass.Visible or LineClass.Profile) Visible.Append(copy, path);
                else (pieces[i].Class switch { LineClass.Beyond => Beyond, LineClass.Hidden => Hidden, LineClass.FarClip => FarClip, LineClass.Ignored => Ignored, _ => Unresolved })
                    .Append((GH_Curve)copy, path);
            }
        }
    }

    private void Emit(IGH_DataAccess da, DrawingBatch batch, TreeSources sources)
    {
        // Grasshopper owns what it was given: a drawing published again gets new copies.
        var trees = _trees ?? new(batch, sources); _trees = null;
        var info = new GH_Structure<GH_String>();
        for (var index = 0; index < batch.Views.Count; index++)
        {
            var view = batch.Views[index];
            if (view.Error is not null) AddRuntimeMessage(GH_RuntimeMessageLevel.Error, view.Error);
            info.Append(new(view.Info + "\n" + "Output tree: " + OutputTree.Describe(view.Settings?.Tree ?? OutputTreeMode.Auto, sources.Kind) + "\n" +
                (index < _effective.Length ? _effective[index] + "\n" : "") + _timing + "\n" + _sceneInfo + "\n" +
                (_sceneDropped is { } dropped ? dropped + "\n" : "") + string.Join("\n", _settingsWarnings.Select(w => w.Text))), new(index));
            // Severity policy (UX §5.2): a warning means the user has to act; a normal run's findings are remarks.
            if (view.Error is null) foreach (var notice in ViewNotices.For(view)) AddRuntimeMessage(Level(notice.Level), notice.Text);
        }
        foreach (var (level, text) in _settingsWarnings) AddRuntimeMessage(level, text);
        if (_sceneDropped is { } droppedNote) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, droppedNote);
        var good = batch.Views.Count(v => v.Error is null);
        Message = good == batch.Views.Count ? $"{good} drawings · {batch.Views.Sum(v => v.Seconds):F1} s" : $"Partial · {good}/{batch.Views.Count} drawings";
        da.SetDataTree(0, trees.Visible); da.SetDataTree(1, trees.Hidden); da.SetDataTree(2, trees.Beyond); da.SetDataTree(3, trees.FarClip); da.SetDataTree(4, trees.Cut); da.SetDataTree(5, trees.Hatch); da.SetDataTree(6, trees.Unresolved); da.SetDataTree(7, trees.Frames); da.SetDataTree(8, info);
        if (Params.Output.Count > 9) da.SetDataTree(9, trees.Ignored);
        if (Params.Output.Count > 10) da.SetDataTree(10, trees.Keys);
    }

    internal static GH_RuntimeMessageLevel Level(NoticeLevel level) => level switch
    {
        NoticeLevel.Error => GH_RuntimeMessageLevel.Error, NoticeLevel.Warning => GH_RuntimeMessageLevel.Warning, _ => GH_RuntimeMessageLevel.Remark,
    };

    private void Refresh(bool preserve)
    {
        if (_removed) return;
        OnPingDocument()?.ScheduleSolution(1, _ =>
        {
            if (_removed) return;
            _internalRefresh = preserve;
            try { ExpireSolution(false); } finally { _internalRefresh = false; }
        });
    }
    /// <summary>A change to what the scene read: read the objects again on the next run.</summary>
    private void DocumentChanged()
    {
        if (_watch?.IsClosed == true) { _drawingCache.Clear(); ClearPreviews(); }
        DropScene(); Invalidate(); Refresh(false);
    }
    /// <summary>A change to view objects only: re-run from the captured scene, or republish the drawing when only their
    /// bake-time text (<c>m2d.bake</c>) changed.</summary>
    private void ViewsChanged() { Park(); Refresh(false); }
    /// <summary>Takes the drawing down like <see cref="Invalidate"/>, but keeps successful results for <see cref="Restore"/>.
    /// Authored view errors are stable; Run now must retry execution failures even with unchanged inputs.</summary>
    private void Park()
    {
        if (_drawing is { Complete: true } drawing &&
            drawing.Views.All(v => v.Reuse == DrawingReuse.Reusable) &&
            _drawingRunKey is not null && _drawingSources is not null)
        {
            DisposeParked();
            _parked = new(drawing, _drawingSources, _drawingRunKey, _drawingGeneration);
            _drawing = null;
        }
        Invalidate(keepParked: true);
    }
    /// <summary>Deletes what nobody uses any more, without the UI thread: tens of thousands of lines take it a third of a second.</summary>
    private static void Discard(IDisposable? old) { if (old is not null) Task.Run(old.Dispose); }
    private void DisposeParked() { Discard(_parked?.Batch); _parked = null; }
    private void DropScene() { Discard(_scene); _scene = null; _sceneKey = null; _sceneSources = null; }
    private void AbandonAccept()
    {
        if (_accepting is not { } accepting) return;
        _accepting = null;
        accepting.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); }, TaskScheduler.Default);
    }
    private void Invalidate(bool keepParked = false)
    {
        Interlocked.Increment(ref _epoch); _requests.Cancel(); _timer?.Stop(); _capture?.Dispose(); _capture = null; AbandonAccept();
        _model = null; _status = null; _state = default;
        lock (_completionSync) { Discard(_completion?.Batch); _completion = null; }
        if (!keepParked) DisposeParked();
        Discard(_drawing); _drawing = null; _trees = null; _drawingSources = null; _drawingRunKey = null; _inputs = null; _started = false; _error = null;
        lock (_progressSync) _progress = null;
        Message = "Cancelled";
    }
    private void DetachWatch()
    { _drawingCache.Clear(); SceneCache.Shared.CompletedVerdicts.ForgetDrawings(_drawingCache.Component); ClearPreviews(); DisposeParked(); DropScene(); if (_watch is not null) { _watch.Changed -= DocumentChanged; _watch.ViewsChanged -= ViewsChanged; _watch.Dispose(); _watch = null; } }
    public override void ClearData()
    {
        if (!_internalRefresh)
        {
            // Any expiry (an input, the menu, Run now) parks a successful drawing; unchanged failures must retry.
            Park();
            if (Params.Input.Count > 1 && Params.Input[1].Sources.Count == 0 &&
                Params.Input[1] is global::Grasshopper.Kernel.Parameters.Param_GenericObject { PersistentDataCount: 0 })
                Message = "Pick a view";
        }
        base.ClearData();
    }
    public override void CollectData()
    {
        base.CollectData();
        // Grasshopper does not solve a component whose required input is empty, unplugged or wired: drop its frames here.
        if (Params.Input[1].VolatileDataCount == 0) ClearPreviews();
    }
    private void EscapePressed(object? sender, EventArgs args)
    { if (Attributes?.Selected == true && _started && _drawing is null) { Invalidate(); OnDisplayExpired(true); } }
    public override void AddedToDocument(GH_Document document)
    { _removed = false; RhinoApp.EscapeKeyPressed += EscapePressed; base.AddedToDocument(document); }
    public override void RemovedFromDocument(GH_Document document)
    {
        RhinoApp.EscapeKeyPressed -= EscapePressed; _removed = true; Invalidate(); _drawingCache.Clear(); DetachWatch(); _timer?.Dispose(); _timer = null;
        base.RemovedFromDocument(document);
    }
    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        if (context == GH_DocumentContext.Close) { Invalidate(); _drawingCache.Clear(); DetachWatch(); }
        base.DocumentContextChanged(document, context);
    }
}
