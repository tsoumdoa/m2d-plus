using System.Reflection;
using Rhino;
using Rhino.DocObjects;
using Rhino.DocObjects.Tables;
using Rhino.Runtime;

namespace M2DPlus.Measurements;

/// <summary>Raises the events of a document. A Rhino without a window raises none, so benches and tests call what Rhino itself
/// calls in RhinoCommon, in Rhino's order, after they have made the change.</summary>
internal static class RhinoEvents
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static void Raise(string callback, RhinoDoc document, params object[] arguments) =>
        (typeof(RhinoDoc).GetMethod(callback, Hidden) ?? throw new MissingMethodException(nameof(RhinoDoc), callback))
            .Invoke(null, [document.RuntimeSerialNumber, .. arguments]);
    private static IntPtr Native(CommonObject? value)
    {
        if (value is null) return IntPtr.Zero;
        var pointer = (IntPtr)typeof(CommonObject).GetMethod("ConstPointer", Hidden)!.Invoke(value, null)!;
        return pointer != IntPtr.Zero ? pointer : throw new InvalidOperationException("Rhino no longer has this " + value.GetType().Name);
    }

    internal static void Added(RhinoDoc document, RhinoObject added) => Raise("OnAddObject", document, Native(added), IntPtr.Zero);
    internal static void Deleted(RhinoDoc document, RhinoObject deleted) => Raise("OnDeleteObject", document, Native(deleted), IntPtr.Zero);
    /// <summary>New geometry under the same id: moved, edited or transformed.</summary>
    internal static void Replaced(RhinoDoc document, RhinoObject old, RhinoObject now)
    {
        Raise("OnReplaceObject", document, Native(old), Native(now));
        Deleted(document, old); Added(document, now);
    }
    internal static void AttributesChanged(RhinoDoc document, RhinoObject changed, ObjectAttributes old) =>
        Raise("OnModifyObjectAttributes", document, Native(changed), Native(old));
    /// <summary>A layer as it is now, apart from the document: what Rhino hands to the event as its old state.</summary>
    internal static Layer Copy(Layer layer) { typeof(Layer).GetMethod("NonConstPointer", Hidden)!.Invoke(layer, null); return layer; }
    internal static void LayerChanged(RhinoDoc document, LayerTableEventType what, int index, Layer? old) =>
        Raise("OnLayerTableEvent", document, (int)what, index, Native(old));
    internal static void DefinitionChanged(RhinoDoc document, InstanceDefinitionTableEventType what, int index) =>
        Raise("OnIdefTableEvent", document, (int)what, index, IntPtr.Zero);
    internal static void MaterialChanged(RhinoDoc document, MaterialTableEventType what, int index) =>
        Raise("OnMaterialTableEvent", document, (int)what, index, IntPtr.Zero);
    internal static void HatchPatternChanged(RhinoDoc document, HatchPatternTableEventType what, int index) =>
        Raise("OnHatchPatternTableEvent", document, (int)what, index, IntPtr.Zero);
    internal static void PropertiesChanged(RhinoDoc document) => Raise("OnDocumentPropertiesChanged", document);
}
