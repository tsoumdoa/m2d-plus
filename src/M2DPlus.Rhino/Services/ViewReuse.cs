using M2DPlus.Core;
using M2DPlus.Core.Sections;

namespace M2DPlus.Rhino.Services;

public enum DrawingReuse { NonReusable, Reusable }

/// <summary>Records execution failure at its origin, including swallowed section refusals and fallback. Child
/// scopes replay their typed outcome; cached scene verdicts must replay it too. Parallel source work shares a flag.</summary>
internal sealed class ReuseScope : IDisposable
{
    private static readonly AsyncLocal<ReuseScope?> Current = new();
    private readonly ReuseScope? _parent = Current.Value;
    private int _failed;
    internal ReuseScope() => Current.Value = this;
    internal bool Reusable => Volatile.Read(ref _failed) == 0;
    internal static void Failed() { if (Current.Value is { } scope) Interlocked.Exchange(ref scope._failed, 1); }
    internal static void Caught(Exception error) { if (error is not Sections.SectionFailure { Reusable: true }) Failed(); }
    public void Dispose() { Current.Value = _parent; if (!Reusable) Failed(); }
}

internal static class ViewReuseKey
{
    internal static string Create(PreparedScene scene, ViewRequest view, NativeSettings settings, bool includeCompatibility = true)
    {
        using var hash = new SceneHash();
        // JSON supplies structural field names/types and escaping; each document is length-prefixed in the hash.
        // Keep the complete value fields, not delimiter-concatenated Revision strings alone.
        hash.Add("completed-view-v1");
        hash.Add(System.Text.Encoding.UTF8.GetString(WorkerCodec.Encode(WorkerCodec.Fingerprint())));
        hash.Add(HldProjection.Policy); hash.Add(Sections.SectionValidation.Policy);
        hash.Add(scene.VisibilityRevision); hash.Add(settings.CullSources); hash.Add(settings.MultipleThreads);
        hash.Add(settings.CameraBounds is not null);
        if (settings.CameraBounds is { } bounds)
        {
            hash.Add(bounds.Min.X); hash.Add(bounds.Min.Y); hash.Add(bounds.Min.Z);
            hash.Add(bounds.Max.X); hash.Add(bounds.Max.Y); hash.Add(bounds.Max.Z);
        }
        hash.Add(scene.MillimetresPerUnit);
        hash.Add(System.Text.Encoding.UTF8.GetString(WorkerCodec.Encode(new
        {
            view.Name, view.Error, view.Direction, view.Kind, view.ObjectId, view.SceneDerivedFrame, view.Note,
            Named = view.Named is { } named ? new { named.Camera, named.X, named.Y, named.Crop, named.Target } : null,
            Cut = view.Cut is { } cut ? new { cut.Plane, cut.Crop, cut.SourceDepth, cut.ScopeEnabled, cut.Exclusion,
                cut.Objects, cut.Layers, cut.FarClip } : null
        })));
        hash.Add(view.Settings?.VisibilityKey());
        // Compute may infer a far-clipping volume for a direction/named view too. Mirror that
        // resolution so those clips also depend on style admission, without keying presentation.
        if (ViewSourceCull.ResolveView(view, scene.Bounds, scene.Tolerance).Cut is { } clipping)
        {
            // Canonical equivalence classes encode the incompatible-source-pair set without serializing
            // O(n²) pairs or any actual pattern/colour/weight. Raw overlap diagnostics depend on this relation.
            var groups = new List<(SectionStyleSnapshot Style, string Representative)>();
            foreach (var pair in scene.SourceMetadata.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var source = pair.Value;
                var selected = clipping.Style(source);
                var style = SectionPolicy.EffectiveStyle(selected, HatchMode.Styles); // Raw SectionDrawing always prepares Styles/Separate.
                var admission = Sections.SectionRegionEngine.StyleAdmission(style);
                string? representative = null;
                if (includeCompatibility && admission is null)
                {
                    representative = groups.FirstOrDefault(g => SectionPolicy.Compatible(g.Style, style)).Representative;
                    if (representative is null) { representative = pair.Key; groups.Add((style, representative)); }
                }
                hash.Add(pair.Key);
                hash.Add(System.Text.Encoding.UTF8.GetString(WorkerCodec.Encode(new
                {
                    Admission = admission,
                    CompatibilityGroup = representative,
                    ViewportBackgroundRemark = admission is null && selected.Background == BackgroundMode.Viewport
                })));
            }
        }
        return hash.Finish();
    }
}

internal static class DrawingMemory
{
    internal static readonly CompletedSetBudget<ViewDrawing> Budget = new(512L * 1024 * 1024);
    internal static long Estimate(ViewDrawing drawing)
    {
        static long Text(string? value) => value is null ? 0 : 24 + value.Length * 2L;
        long bytes = 4096 + Text(drawing.Name) + Text(drawing.Error) + WorkerCodec.Encode(drawing.Report).LongLength * 2;
        var metadata = new MetadataBytes();
        foreach (var piece in drawing.Items)
            bytes = checked(bytes + piece.EstimatedBytes);
        // Each piece references its source snapshot; it does not own another copy of its pattern/path strings.
        foreach (var source in drawing.Items.Select(p => p.Source).Concat(drawing.Regions.Concat(drawing.OverlapOnlyRegions).Select(r => r.Source)))
            bytes = checked(bytes + metadata.Source(source));
        foreach (var region in drawing.Regions.Concat(drawing.OverlapOnlyRegions))
        {
            bytes = checked(bytes + 1024 + region.SourcePath.LongLength * 4 + metadata.Style(region.Region.Style) + Text(region.Region.Id) + Text(region.Region.Uncertainty) +
                region.Region.SourceIds.Sum(Text) + (long)(region.Region.Hatch?.MemoryEstimate() ?? 0));
            foreach (var loop in region.Region.Loops)
                bytes = checked(bytes + 256 + (long)loop.Curve.MemoryEstimate() + loop.Edges.Sum(e => 128 + (long)e.Curve.MemoryEstimate()));
        }
        return checked(bytes + drawing.Diagnostics.Sum(Text) + drawing.Phases.Seconds.Keys.Sum(Text));
    }

    // Count the retained object graph, not JSON field names/numeric spellings, which are not retained metadata.
    // Fixed record allowances round up x64 object sizes; collections allow a List's spare capacity as well as arrays.
    private sealed class MetadataBytes
    {
        private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
        private long Text(string value) => _seen.Add(value) ? (31 + value.Length * 2L) / 8 * 8 : 0;
        private long Array<T>(T[] values, int elementBytes) => _seen.Add(values) ? 24 + values.LongLength * elementBytes : 0;
        private long Numbers(IReadOnlyList<double> values) => _seen.Add(values) ? 96 + values.Count * 16L : 0;
        internal long Source(SourceSection source) => !_seen.Add(source) ? 0 : checked(128 + Text(source.LayerPath) + Text(source.Rule) +
            Array(source.ObjectIds, 16) + Array(source.LayerIds, 16) + Style(source.Style));
        internal long Style(SectionStyleSnapshot style)
        {
            if (!_seen.Add(style)) return 0;
            long bytes = 192;
            if (_seen.Add(style.Boundary)) bytes += 80 + Text(style.Boundary.LinetypeName) + Numbers(style.Boundary.LinetypeSegments);
            if (style.Pattern is not { } pattern || !_seen.Add(pattern)) return bytes;
            bytes += 64 + Text(pattern.Name);
            if (!_seen.Add(pattern.Lines)) return bytes;
            bytes += 96 + pattern.Lines.Count * 16L;
            foreach (var line in pattern.Lines)
                if (_seen.Add(line)) bytes += 80 + Numbers(line.Dashes);
            return bytes;
        }
    }
}
