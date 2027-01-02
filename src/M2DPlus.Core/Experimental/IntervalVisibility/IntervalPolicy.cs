namespace M2DPlus.Core.Experimental.IntervalVisibility;

/// <summary>The engine's name and its versioned precision policy.</summary>
public static class IntervalPolicy
{
    // The only place the engine is named. The owner may still change it.
    public const string Key = "m2d";
    public const string Label = "M2D+";
    public const string Name = Label + " (experimental)";

    /// <summary>Keyed only by drawings that use this engine. Change it whenever the same input may draw differently.</summary>
    public const string Identity = "interval-v10/cuts-and-outlines-from-surfaces/every-line-once/own-mesher/mesh0.01-to-0.1mm-and-to-0.8-by-memory-any-aspect/line0.1mesh/own-face=mesh+line-or-below-the-facet/outline=own-face-on-both-sides/free-curve=any-face-2.5mesh/flush-angle=4";

    /// <summary>How far curved faces may lie from their facets, unless the drawing tolerance asks for less.</summary>
    public const double MeshMillimetres = .1;
    /// <summary>The finest mesh worth making. At 0.001 mm a large scene fits as triangles but not in the steps after, so it was meshed twice for nothing.</summary>
    public const double FinestMillimetres = .01;
    public static double MeshTolerance(double tolerance, double millimetresPerUnit) =>
        Math.Clamp(tolerance, FinestMillimetres / millimetresPerUnit, MeshMillimetres / millimetresPerUnit);
    /// <summary>The coarsest mesh worth drawing with. Beyond it a view goes to HLD.</summary>
    public const double CoarsestMillimetres = .8;
    public static bool IsCoarsest(double mesh, double millimetresPerUnit) => mesh * millimetresPerUnit > CoarsestMillimetres * .999;
    /// <summary>Draws with the finest mesh that fits the memory: each time a step refuses, the next mesh is twice as coarse.</summary>
    public static (T Drawing, bool Coarser) WithinMemory<T>(double meshTolerance, double millimetresPerUnit, Func<double, T> draw)
    {
        var usual = MeshMillimetres / millimetresPerUnit;
        for (var mesh = meshTolerance; ; mesh = mesh < usual ? usual : mesh * 2) // so the last one is exactly the coarsest
            try { return (draw(mesh), mesh > meshTolerance); }
            catch (Exception error) when (MemoryRefusal.Is(error) && !IsCoarsest(mesh, millimetresPerUnit)) { }
    }
    /// <summary>How far a sampled line may lie from its true curve. Small beside the mesh error: the two add up.</summary>
    public static double LineTolerance(double meshTolerance) => meshTolerance / 10;
    /// <summary>How far under a surface a curve that names no face may lie and still count as drawn on it: 2.5 times the finest mesh (0.25 mm),
    /// whichever mesh was used, and never less than what the mesh in use can tell. In the owner's models HLD shows such curves up to about 0.2 mm and hides them from 0.3 mm.</summary>
    public static double FreeCurveError(double finestMesh, double mesh) => Math.Max(finestMesh * 2.5, mesh + LineTolerance(mesh));
}
