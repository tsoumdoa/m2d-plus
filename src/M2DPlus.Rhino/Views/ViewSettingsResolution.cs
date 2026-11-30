using M2DPlus.Core;
using M2DPlus.Rhino.Services;
using Rhino.Geometry;

namespace M2DPlus.Rhino.Views;

/// <summary>The host's settings/depth resolution, shared with the licensed regression tests.</summary>
internal static class ViewSettingsResolution
{
    internal static SettingsResolution Resolve(BoundingBox bounds, IReadOnlyList<ViewRequest> views,
        IReadOnlyList<ViewSettingsContext> contexts, IReadOnlyList<IReadOnlyList<string>> inputBranches,
        DocumentUnits units, EditorSettings editor, IReadOnlyList<string?> depth)
    {
        // Tolerance can come from the menu, view object or input. Resolve that inheritance
        // before framing: auto depth must measure from the same front plane as native HLD.
        var preliminary = Settings.Resolve(contexts, inputBranches, units, editor, depth);
        var framed = contexts.Select((c, i) => c with
        { SceneDepth = views[i].SceneDepth(bounds, preliminary.Views[i].Tolerance) }).ToArray();
        return Settings.Resolve(framed, inputBranches, units, editor, depth);
    }
}
