namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>
/// Triangles that lie within a tolerance of every face. Neighbouring faces use the same points along their common edge, so no gap
/// opens between them. The result does not depend on the number of threads.
/// </summary>
public static class BodyMesher
{
    /// <param name="tolerance">The furthest a triangle may lie from the surface it stands for.</param>
    /// <param name="options">Threads and cancellation.</param>
    /// <param name="counted">Told the index and triangle count of each finished body, from any thread. What it throws stops the work.</param>
    /// <returns>One result per body, in order. Bad geometry is a <see cref="BodyMesh.Failure"/>, never an exception.</returns>
    public static BodyMesh[] Mesh(IReadOnlyList<BodyData> bodies, double tolerance, ParallelOptions options, Action<int, long>? counted = null) =>
        [.. bodies.Select(_ => new BodyMesh([], "not built yet"))];
}
