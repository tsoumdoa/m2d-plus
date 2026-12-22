using M2DPlus.Core;
using M2DPlus.Core.Placement;
using M2DPlus.Core.Views;
using Rhino.Geometry;

namespace M2DPlus.Rhino.Services;

/// <summary>Parallel-view separation only. Invalid or touching bounds always survive.</summary>
internal static class ViewSourceCull
{
    internal static double Margin(double tolerance, double magnitude) =>
        ViewSourceBounds.Margin(tolerance, magnitude);

    internal static ViewRequest ResolveView(ViewRequest view, BoundingBox scene, double tolerance)
    {
        if (view.Settings is { } effective)
        {
            if (view.Named is { } named) view = view with { Named = named with { Crop = effective.Crop } };
            if (view.Cut is null && view.Error is null)
            {
                var frame = view.Resolve(scene, effective.Tolerance);
                if (effective.FarClip != FarClipMode.None && scene.IsValid &&
                    -scene.GetCorners().Min(frame.Plane.DistanceTo) >= effective.Depth - effective.Tolerance)
                    view = view with { Cut = new CutFrame(frame.Plane, effective.Crop && view.Named is not null ? frame : null,
                        effective.Depth, false, false, Array.Empty<Guid>(), Array.Empty<Guid>(), null) };
            }
            if (view.Cut is { } cut) view = view with { Cut = cut with { SourceDepth = effective.Depth, FarClip = effective.FarClip } };
        }
        return view;
    }

    /// <summary>What a resolved view culls against.</summary>
    private sealed record CullVolume(Rectangle3d Frame, Rectangle3d? Crop, double? Far, CutFrame? Cut, double Tolerance)
    {
        /// <summary>Null when the view culls nothing.</summary>
        internal static CullVolume? Of(ViewRequest view, BoundingBox scene, double tolerance)
        {
            if (view.Error is not null) return null; // Perspective requests are rejected by view resolution.
            var frame = view.Resolve(scene, tolerance);
            var crop = view.Cut?.Crop ?? (view.Named is { Crop: true } ? frame : (Rectangle3d?)null);
            var far = view.Cut is { SourceDepth: >= 0 } cut && cut.FarClip != FarClipMode.None ? cut.SourceDepth : null;
            return crop is null && far is null ? null : new(frame, crop, far, view.Cut, tolerance);
        }

        /// <summary>The one cull decision, for the solve and for its reuse key. <paramref name="source"/> must enclose the
        /// source: Rhino's tight boxes fall short of curved surfaces, by percents of the size and differently in every frame.</summary>
        internal bool Excludes(BoundingBox source, SourceSection section)
        {
            if (!source.IsValid) return false;
            var plane = Frame.Plane; var far = Cut?.Participates(section) == true ? Far : null;
            var corners = source.GetCorners();
            var magnitude = Math.Max(corners.Max(p => p.DistanceTo(Point3d.Origin)), plane.Origin.DistanceTo(Point3d.Origin));
            if (far is { } depth) magnitude = Math.Max(magnitude, (plane.Origin - plane.Normal * depth).DistanceTo(Point3d.Origin));
            // Placing a mesh rounds its vertices to single precision, up to half of float's epsilon (2^-23) of their
            // distance from the origin: they can leave the enclosing box by that much.
            return Outside(new BoundingBox(corners, Transform.PlaneToPlane(plane, Plane.WorldXY)), Crop, far,
                Margin(Tolerance, magnitude) + Math.ScaleB(magnitude, -23));
        }
    }

    /// <summary>The scene leaves this resolved view's drawing may depend on, in scene order; null when none can be ruled
    /// out. Contains what the solve uses: the same <see cref="CullVolume.Excludes"/> on the same boxes as
    /// <see cref="Filter"/>, and <see cref="SectionProjectionBounds"/>'s in-front test on the box it reads.
    /// A solve decides each source on its own, so equal content here means an equal set there.</summary>
    internal static IReadOnlyList<SceneLeaf>? Dependencies(PreparedScene scene, ViewRequest view, bool cullSources)
    {
        var tolerance = view.Settings?.Tolerance ?? scene.Tolerance;
        if (!cullSources || CullVolume.Of(view, scene.Bounds, tolerance) is not { } volume) return null;
        // Pipe eligibility inspects every culled-in source, including those in front of the cut.
        var front = view.Settings?.Visibility == VisibilityMode.Pipes ? null : view.Cut;
        var kept = new List<SceneLeaf>();
        for (var i = 0; i < scene.TransportLeaves.Count; i++)
        {
            var leaf = scene.TransportLeaves[i];
            if (volume.Excludes(leaf.Enclosure, leaf.Section)) continue;
            if (front?.Participates(leaf.Section) == true && SectionProjectionBounds.InFront(scene.FrameBounds[i].Bounds, front.Plane, tolerance) &&
                SectionProjectionBounds.InFront(scene.LooseBounds(i), front.Plane, tolerance)) continue;
            kept.Add(leaf);
        }
        return kept;
    }

    /// <summary>The culled sources that can reach the drawing: a cut participant wholly in front of the cut cannot.</summary>
    internal static IReadOnlyList<PreparedLeaf> Drawn(IReadOnlyList<PreparedLeaf> culled, ViewRequest view, BoundingBox scene, double tolerance) =>
        view.Cut is not { } cut || CullVolume.Of(view, scene, tolerance) is null ? culled : culled.Where(s =>
            !cut.Participates(s) || !SectionProjectionBounds.InFront(s.Geometry.GetBoundingBox(false), cut.Plane, tolerance)).ToArray();

    internal static IReadOnlyList<PreparedLeaf> Filter(IReadOnlyList<PreparedLeaf> sources, ViewRequest view,
        BoundingBox scene, double tolerance, CancellationToken token)
    {
        if (CullVolume.Of(view, scene, tolerance) is not { } volume) return sources;
        var kept = new List<PreparedLeaf>(sources.Count);
        for (int i = 0; i < sources.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = sources[i];
            if (!volume.Excludes(source.Enclosure ?? source.Geometry.GetBoundingBox(false), source.Section)) kept.Add(source);
            if ((i & 127) == 0 || i + 1 == sources.Count)
                NativeDrawing.ReportStep(ViewSteps.Culling, i + 1, sources.Count);
        }
        return kept.Count == sources.Count ? sources : kept;
    }

    // Z points toward the viewer; retained depth is z >= -depth. Do not cull the near side:
    // scope exclusions and native clipping behaviour need their existing route-specific treatment.
    internal static bool Outside(BoundingBox box, Rectangle3d? crop, double? depth, double margin)
    {
        if (!box.IsValid || !double.IsFinite(margin)) return false;
        return ViewSourceBounds.Outside(new(new(box.Min.X, box.Min.Y, box.Min.Z), new(box.Max.X, box.Max.Y, box.Max.Z)),
            crop is { IsValid: true } c ? new Frame2(c.X.Min, c.Y.Min, c.X.Max, c.Y.Max) : null, depth, margin);
    }
}
