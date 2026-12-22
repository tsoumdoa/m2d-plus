using M2DPlus.Core;
using M2DPlus.Core.Sections;
using Rhino.Geometry;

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
        hash.Add("completed-view-v2");
        hash.Add(System.Text.Encoding.UTF8.GetString(WorkerCodec.Encode(WorkerCodec.Fingerprint())));
        hash.Add(HldProjection.Policy); hash.Add(Sections.SectionValidation.Policy);
        void Point(Point3d p) { hash.Add(p.X); hash.Add(p.Y); hash.Add(p.Z); }
        // Compute may infer a far-clipping volume for a direction/named view too: key what the solve will see.
        var resolved = ViewSourceCull.ResolveView(view, scene.Bounds, scene.Tolerance);
        var sources = ViewSourceCull.Dependencies(scene, resolved, settings.CullSources);
        hash.Add(sources is not null);
        if (sources is null) hash.Add(scene.VisibilityRevision);
        else
        {
            // Everything the solve reads from the whole scene, then the content of the sources it can use.
            // SourceItem, conversion notes and the culled count also follow the scene; presentation renews those.
            hash.Add(scene.Tolerance); hash.Add(scene.Millimetres); hash.Add(scene.AngleTolerance);
            hash.Add(scene.Unsupported.Count);
            foreach (var pair in scene.Unsupported.OrderBy(p => p.Key, StringComparer.Ordinal)) { hash.Add(pair.Key); hash.Add(pair.Value); }
            // Camera radius, inferred far clip, auto depth and raster resolution. An uncropped cut also frames input
            // boxes (DrawingFrames), but only parts inside its depth, so only those of the sources below.
            Point(scene.Bounds.Min); Point(scene.Bounds.Max);
            // The memory budget of Raster and M2D+, and so their sampling and meshes, follows the cost of the whole scene.
            if (view.Settings?.Visibility.UsesMeshes() == true) hash.Add(System.Text.Encoding.UTF8.GetString(WorkerCodec.Encode(scene.Cost)));
            hash.Add(sources.Count);
            foreach (var l in sources)
            {
                hash.Add(l.Identity); hash.Add(l.Key); hash.Add(l.Path); hash.Add(l.Chain);
                hash.Add(l.Section.Transparent); hash.Add(l.Section.ObjectIds); hash.Add(l.Section.LayerIds);
            }
        }
        hash.Add(settings.CullSources); hash.Add(settings.MultipleThreads);
        hash.Add(settings.CameraBounds is not null);
        if (settings.CameraBounds is { } bounds) { Point(bounds.Min); Point(bounds.Max); }
        hash.Add(scene.MillimetresPerUnit);
        hash.Add(System.Text.Encoding.UTF8.GetString(WorkerCodec.Encode(new
        {
            view.Name, view.Error, view.Direction, view.Kind, view.ObjectId, view.SceneDerivedFrame, view.Note,
            Named = view.Named is { } named ? new { named.Camera, named.X, named.Y, named.Crop, named.Target } : null,
            Cut = view.Cut is { } cut ? new { cut.Plane, cut.Crop, cut.SourceDepth, cut.ScopeEnabled, cut.Exclusion,
                cut.Objects, cut.Layers, cut.FarClip } : null
        })));
        hash.Add(view.Settings?.VisibilityKey());
        // Clips, including inferred ones, depend on style admission; key that without keying presentation.
        if (resolved.Cut is { } clipping)
        {
            // Canonical equivalence classes encode the incompatible-source-pair set without serializing
            // O(n²) pairs or any actual pattern/colour/weight. Raw overlap diagnostics depend on this relation.
            var groups = new List<(SectionStyleSnapshot Style, string Representative)>();
            foreach (var leaf in (sources ?? scene.TransportLeaves).OrderBy(l => l.Identity, StringComparer.Ordinal))
            {
                var source = leaf.Section;
                var selected = clipping.Style(source);
                var style = SectionPolicy.EffectiveStyle(selected, HatchMode.Styles); // Raw SectionDrawing always prepares Styles/Separate.
                var admission = Sections.SectionRegionEngine.StyleAdmission(style);
                string? representative = null;
                if (includeCompatibility && admission is null)
                {
                    representative = groups.FirstOrDefault(g => SectionPolicy.Compatible(g.Style, style)).Representative;
                    if (representative is null) { representative = leaf.Identity; groups.Add((style, representative)); }
                }
                hash.Add(leaf.Identity);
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
