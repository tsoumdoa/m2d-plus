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

    /// <summary>What a resolved view culls against; null when it culls nothing.</summary>
    private static (Rectangle3d Frame, Rectangle3d? Crop, double? Far)? Volume(ViewRequest view, BoundingBox scene, double tolerance)
    {
        if (view.Error is not null) return null; // Perspective requests are rejected by view resolution.
        var frame = view.Resolve(scene, tolerance);
        var crop = view.Cut?.Crop ?? (view.Named is { Crop: true } ? frame : (Rectangle3d?)null);
        var far = view.Cut is { SourceDepth: >= 0 } cut && cut.FarClip != FarClipMode.None ? cut.SourceDepth : null;
        return crop is null && far is null ? null : (frame, crop, far);
    }

    private static double Magnitude(BoundingBox world, (Rectangle3d Frame, Rectangle3d? Crop, double? Far) volume)
    {
        double magnitude = world.IsValid ? world.GetCorners().Max(p => p.DistanceTo(Point3d.Origin)) : double.NaN;
        var plane = volume.Frame.Plane;
        magnitude = Math.Max(magnitude, plane.Origin.DistanceTo(Point3d.Origin));
        return volume.Far is { } far ? Math.Max(magnitude, (plane.Origin - plane.Normal * far).DistanceTo(Point3d.Origin)) : magnitude;
    }

    /// <summary>The scene leaves this resolved view's drawing may depend on, in scene order; null when none can be ruled
    /// out. Always a superset of what the solve uses: it repeats <see cref="Filter"/>'s test on a box that encloses the
    /// one the solve reads, and <see cref="SectionProjectionBounds"/>'s in-front test on the same box.
    /// A solve decides each source on its own, so equal content here means an equal set there.</summary>
    internal static IReadOnlyList<SceneLeaf>? Dependencies(PreparedScene scene, ViewRequest view, bool cullSources)
    {
        var tolerance = view.Settings?.Tolerance ?? scene.Tolerance;
        if (!cullSources || Volume(view, scene.Bounds, tolerance) is not { } volume) return null;
        var toFrame = Transform.PlaneToPlane(volume.Frame.Plane, Plane.WorldXY);
        // Pipe eligibility inspects every culled-in source, including those in front of the cut.
        var front = view.Settings?.Visibility == VisibilityMode.Pipes ? null : view.Cut;
        var kept = new List<SceneLeaf>();
        for (var i = 0; i < scene.TransportLeaves.Count; i++)
        {
            var leaf = scene.TransportLeaves[i]; var definition = leaf.Geometry.Value.Enclosure;
            var participates = view.Cut?.Participates(leaf.Section) == true;
            if (definition.IsValid)
            {
                var world = new BoundingBox(definition.GetCorners(), PreparedScene.Combined(leaf.Chain));
                // The solve's box of a mesh in the view frame comes from vertices rounded to single precision, also when they
                // are stored in double: up to half of float's epsilon (2^-23, 1.2e-7) of their distance from the origin.
                // Untransformed boxes, as read here for the definition and for the in-front test, carry no such error.
                var magnitude = Magnitude(world, volume); var rounding = Math.ScaleB(magnitude, -23);
                var box = new BoundingBox(world.GetCorners(), toFrame);
                if (Outside(box, volume.Crop, participates ? volume.Far : null, Margin(tolerance, magnitude) + rounding)) continue;
                if (front is not null && participates && SectionProjectionBounds.InFront(scene.FrameBounds[i].Bounds, front.Plane, tolerance) &&
                    SectionProjectionBounds.InFront(scene.LooseBounds(i), front.Plane, tolerance)) continue;
            }
            kept.Add(leaf);
        }
        return kept;
    }

    /// <summary>The culled sources that can reach the drawing: a cut participant wholly in front of the cut cannot.</summary>
    internal static IReadOnlyList<PreparedLeaf> Drawn(IReadOnlyList<PreparedLeaf> culled, ViewRequest view, BoundingBox scene, double tolerance) =>
        view.Cut is not { } cut || Volume(view, scene, tolerance) is null ? culled : culled.Where(s =>
            !cut.Participates(s) || !SectionProjectionBounds.InFront(s.Geometry.GetBoundingBox(false), cut.Plane, tolerance)).ToArray();

    internal static IReadOnlyList<PreparedLeaf> Filter(IReadOnlyList<PreparedLeaf> sources, ViewRequest view,
        BoundingBox scene, double tolerance, CancellationToken token)
    {
        if (Volume(view, scene, tolerance) is not { } volume) return sources;
        var transform = Transform.PlaneToPlane(volume.Frame.Plane, Plane.WorldXY);
        var kept = new List<PreparedLeaf>(sources.Count);
        for (int i = 0; i < sources.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = sources[i];
            // Capture/Prepare expands blocks into owned leaves with the full instance transform.
            // Asking for the box in this frame is tighter than rotating a world axis-aligned box.
            var world = source.Geometry.GetBoundingBox(false);
            var bounds = source.Geometry.GetBoundingBox(transform);
            if (!Outside(bounds, volume.Crop, volume.Far is not null && view.Cut!.Participates(source) ? volume.Far : null,
                Margin(tolerance, Magnitude(world, volume)))) kept.Add(source);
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
