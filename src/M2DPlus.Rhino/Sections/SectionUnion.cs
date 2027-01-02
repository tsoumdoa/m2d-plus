using Rhino.Geometry;

namespace M2DPlus.Rhino.Sections;

/// <summary>Joins cut areas that touch or overlap. Rhino first divides the plane into cells along all borders, and then joins the cells in which it is given a
/// place. Either step leaves out a cell now and then and says nothing, and the second may fill a hole. So both are checked.</summary>
internal static class SectionUnion
{
    /// <param name="Inside">A place in the cell, well away from its border.</param>
    /// <param name="Room">How far away that is.</param>
    /// <param name="Areas">The numbers of the areas that cover the cell. A hole has none.</param>
    private sealed record Cell(Point3d Inside, double Room, double Size, int[] Areas);

    /// <summary>The joined faces, each with the numbers of the areas it is made of. Fails rather than lose one.</summary>
    internal static List<(Brep Face, int[] Areas)> Join(IReadOnlyList<Brep> areas, Curve[] borders, SectionRequest request, Func<Curve[], Plane, double, CurveBooleanRegions?>? arrangement = null)
    {
        var (plane, tolerance) = (request.Plane, request.Tolerance);
        using var divided = arrangement is null ? Curve.CreateBooleanRegions(borders, plane, false, tolerance) : arrangement(borders, plane, tolerance);
        var cells = divided is null ? [] : Cells(divided, areas, tolerance); var cut = cells.Where(c => c.Areas.Length > 0).ToArray();
        // Where two borders lie closer together than the tolerance, one of them may be used for both.
        var strips = areas.Select(a => .5 * tolerance * a.Edges.Sum(e => e.GetLength())).ToArray();
        for (var k = 0; k < areas.Count; k++)
        {
            var own = cut.Where(c => c.Areas.Contains(k)).ToArray();
            if (own.Length == 0 || Math.Abs(own.Sum(c => c.Size) - SectionGeometry.Area(areas[k])) > strips[k]) throw new SectionFailure("Style-compatible union arrangement failed.", reusable: false);
        }
        // Rhino ignores a place that is closer to a border than the tolerance. And areas that are a tolerance apart must stay apart.
        using var joined = Curve.CreateBooleanRegions(borders, plane, cut.Select(c => c.Inside), true, .5 * Math.Min(tolerance, cut.Min(c => c.Room)));
        var faces = new List<Brep>();
        try
        {
            for (var i = 0; i < (joined?.RegionCount ?? 0); i++)
            {
                var loops = joined!.RegionCurves(i);
                try { faces.AddRange(SectionGeometry.PlanarRegions(loops, request)); }
                finally { foreach (var loop in loops) loop.Dispose(); }
            }
            bool IsRight(Cell cell) => faces.Any(f => SectionGeometry.Contains(f, cell.Inside, tolerance)) == cell.Areas.Length > 0 || cell.Areas.Length == 0 && cell.Room <= tolerance;
            if (!cells.All(IsRight) || Math.Abs(faces.Sum(SectionGeometry.Area) - cut.Sum(c => c.Size)) > strips.Sum()) throw new SectionFailure("Style-compatible region union failed.", reusable: false);
            return faces.ConvertAll(f => (f, cut.Where(c => SectionGeometry.Contains(f, c.Inside, tolerance)).SelectMany(c => c.Areas).Distinct().Order().ToArray()));
        }
        catch { foreach (var face in faces) face.Dispose(); throw; }
    }

    private static List<Cell> Cells(CurveBooleanRegions divided, IReadOnlyList<Brep> areas, double tolerance)
    {
        var cells = new List<Cell>();
        for (var i = 0; i < divided.RegionCount; i++)
        {
            var loops = divided.RegionCurves(i); var faces = Brep.CreatePlanarBreps(loops, tolerance) ?? [];
            try
            {
                foreach (var face in faces)
                {
                    var (inside, room) = Inside(face, loops, tolerance); using var mass = AreaMassProperties.Compute(face);
                    if (room > 0 && mass is not null) cells.Add(new(inside, room, mass.Area, [.. Enumerable.Range(0, areas.Count).Where(k => SectionGeometry.Contains(areas[k], inside, tolerance))]));
                }
            }
            finally { foreach (var loop in loops) loop.Dispose(); foreach (var face in faces) face.Dispose(); }
        }
        return cells;
    }

    /// <summary>The middle of the triangle that is farthest from the border, and how far that is.</summary>
    private static (Point3d Inside, double Room) Inside(Brep face, Curve[] loops, double tolerance)
    {
        var (inside, room) = (Point3d.Unset, 0d); var meshes = Mesh.CreateFromBrep(face, MeshingParameters.FastRenderMesh) ?? [];
        try
        {
            foreach (var mesh in meshes) foreach (var f in mesh.Faces)
            {
                var p = ((Point3d)mesh.Vertices[f.A] + (Point3d)mesh.Vertices[f.B] + (Point3d)mesh.Vertices[f.C]) / 3; if (!SectionGeometry.Contains(face, p, tolerance)) continue;
                var near = loops.Min(l => l.ClosestPoint(p, out var t) ? l.PointAt(t).DistanceTo(p) : 0); if (near > room) (inside, room) = (p, near);
            }
        }
        finally { foreach (var mesh in meshes) mesh.Dispose(); }
        return (inside, room);
    }
}
