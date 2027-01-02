using M2DPlus.Core.Sections;
using Rhino;
using Rhino.DocObjects;

namespace M2DPlus.Rhino.Services;

/// <summary>What the objects on a layer have in common. Rhino is asked once for each layer, not for each object. True only until the
/// document can change: for one slice of a reading, or for one event.</summary>
internal sealed class LayerFacts(RhinoDoc document)
{
    private readonly LayerFact?[] _layers = new LayerFact?[document.Layers.Count];
    internal RhinoDoc Document => document;
    internal bool Has(int index) => index >= 0 && index < _layers.Length;
    internal LayerFact this[int index] => Has(index) ? _layers[index] ??= new(document, document.Layers[index]) : new(document, document.Layers[index]);
}

internal sealed class LayerFact
{
    private readonly Lazy<SectionStyleSnapshot?> _style;
    internal LayerFact(RhinoDoc document, Layer layer)
    {
        Index = layer.Index; Id = layer.Id; Path = layer.FullPath; IsOn = On(document, layer);
        Width = layer.PlotWeight; Colour = unchecked((uint)layer.Color.ToArgb()); Material = layer.RenderMaterialIndex;
        var names = Path.Split("::");
        Excluded = names[0].Equals(M2DPlus.Rhino.Views.ViewBoxes.LayerName, StringComparison.OrdinalIgnoreCase) ? SceneCapture.Exclusion.ViewBox
            : names.Contains("M2D+") ? SceneCapture.Exclusion.Baked : SceneCapture.Exclusion.None;
        Glass = names.Any(s => s.Contains("glass", StringComparison.OrdinalIgnoreCase) || s.Contains("glazing", StringComparison.OrdinalIgnoreCase));
        _style = new(() => { using var style = layer.GetCustomSectionStyle(); return style is null ? null : SectionCapture.Snapshot(document, style, 0, 0); });
    }
    internal int Index { get; }
    internal Guid Id { get; }
    internal string Path { get; }
    /// <summary>The layer and all its parents are on.</summary>
    internal bool IsOn { get; }
    internal double Width { get; }
    internal uint Colour { get; }
    internal int Material { get; }
    /// <summary>Why nothing on this layer is ever scene geometry.</summary>
    internal SceneCapture.Exclusion Excluded { get; }
    internal bool Glass { get; }
    /// <summary>The section style of an object that takes it from its layer.</summary>
    internal SectionStyleSnapshot Style(uint colour, uint print) => _style.Value is { } style
        ? style with { ObjectColour = colour, ObjectPrintColour = print } : SectionStyleSnapshot.Default(colour, print);

    private static bool On(RhinoDoc document, Layer? layer)
    {
        for (; layer is { IsVisible: true }; layer = document.Layers.FindId(layer.ParentLayerId))
            if (layer.ParentLayerId == Guid.Empty) return true;
        return false;
    }
}
