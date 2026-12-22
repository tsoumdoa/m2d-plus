namespace M2DPlus.Core.Experimental.IntervalVisibility;

/// <summary>The engine's name, its versioned precision policy, and its memory estimate per triangle.</summary>
public static class IntervalPolicy
{
    // The only place the engine is named. The owner may still change it.
    public const string Key = "m2d";
    public const string Label = "M2D+";
    public const string Name = Label + " (experimental)";

    /// <summary>Keyed only by drawings that use this engine. Change it whenever the same input may draw differently.</summary>
    public const string Identity = "interval-v3/mesh0.1mm-or-8x/line0.1mesh/own-face=mesh+line-or-below-facet/flush-angle=4";

    /// <summary>How far curved faces may lie from their facets, unless the drawing tolerance asks for less.</summary>
    public const double MeshMillimetres = .1;
    public static double MeshTolerance(double tolerance, double millimetresPerUnit) => Math.Min(tolerance, MeshMillimetres / millimetresPerUnit);
    public static double CoarserMeshTolerance(double meshTolerance, double millimetresPerUnit) => Math.Max(meshTolerance * 8, MeshMillimetres / millimetresPerUnit);
    /// <summary>Draws with the usual mesh. When any step refuses for memory, draws once more with a coarser one, before the view goes to HLD.</summary>
    public static (T Drawing, bool Coarser) WithinMemory<T>(double meshTolerance, double millimetresPerUnit, Func<double, T> draw)
    {
        try { return (draw(meshTolerance), false); }
        catch (Exception error) when (MemoryRefusal.Is(error)) { return (draw(CoarserMeshTolerance(meshTolerance, millimetresPerUnit)), true); }
    }
    /// <summary>How far a sampled line may lie from its true curve. Small beside the mesh error: the two add up.</summary>
    public static double LineTolerance(double meshTolerance) => meshTolerance / 10;

    // Rhino's mesh and the extracted triangle are what Raster already counts; the rest is this engine's own copy and its cell lists.
    public static long MeshBytes(long triangles) => checked(RasterVisibility.RasterPolicy.MeshBytes(triangles) + triangles * (IntervalEngine.TriangleBytes + 16));
}
