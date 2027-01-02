using Rhino.Geometry;
using Rhino.Geometry.Intersect;

namespace M2DPlus.Rhino.Sections;

/// <summary>Joins cut areas that touch or overlap. Rhino first divides the plane into cells along all borders, and then joins the cells in which it is given a
/// place. Either step leaves out a cell now and then and says nothing, and the second may fill a hole. So the result is checked on both sides of every border.</summary>
internal static class SectionUnion
{
    /// <param name="Inside">A place in the cell.</param>
    /// <param name="Room">How far that is from the border of the cell.</param>
    /// <param name="Areas">The numbers of the areas that cover it. A hole has none.</param>
    private sealed record Cell(Point3d Inside, double Room, int[] Areas);

    /// <summary>The joined faces, each with the numbers of the areas it is made of. Fails rather than lose one.</summary>
    internal static List<(Brep Face, int[] Areas)> Join(IReadOnlyList<Brep> areas, Curve[] borders, SectionRequest request, Func<Curve[], Plane, double, CurveBooleanRegions?>? arrangement = null)
    {
        var (plane, tolerance) = (request.Plane, request.Tolerance); var boxes = areas.Select(a => { var box = a.GetBoundingBox(false); box.Inflate(tolerance); return box; }).ToArray();
        int[] Covering(Point3d p) => [.. Enumerable.Range(0, areas.Count).Where(k => boxes[k].Contains(p) && SectionGeometry.Contains(areas[k], p, tolerance))];
        // Areas that are a tolerance apart must stay apart, so it begins with half of it.
        var fine = .5 * tolerance; var missing = new List<Point3d>(); var own = borders.SelectMany(b => Sides(b, plane)).ToArray();
        for (var turn = 0; turn < 6; turn++)
        {
            var (cells, sides) = (new List<Cell>(), own.ToList());
            using (var divided = arrangement is null ? Curve.CreateBooleanRegions(borders, plane, false, fine) : arrangement(borders, plane, fine))
            for (var i = 0; i < (divided?.RegionCount ?? 0); i++)
            {
                var loops = divided!.RegionCurves(i); var made = Brep.CreatePlanarBreps(loops, fine) ?? []; sides.AddRange(loops.SelectMany(l => Sides(l, plane)));
                foreach (var face in made) { var (inside, away) = Inside(face, loops, plane, fine); if (away > 0) cells.Add(new(inside, away, Covering(inside))); face.Dispose(); }
                foreach (var loop in loops) loop.Dispose();
            }
            // Rhino ignores a place that is closer to a border than the tolerance it gets. It must get the same one both times, or it sees other cells the second time.
            var cut = cells.Where(c => c.Areas.Length > 0).ToArray(); var room = cut.Length > 0 ? cut.Min(c => c.Room) : fine; if (room < 2 * fine) { fine = .4 * room; continue; }
            var apart = 1.25 * fine;
            var places = cells.Select(c => c.Inside).Concat(sides.Where(s => s.Length > 4 * apart).SelectMany(s => new[] { s.At + apart * s.Aside, s.At - apart * s.Aside })).ToArray();
            var given = cut.Select(c => c.Inside).Concat(missing).ToArray(); var faces = new List<Brep>(); var sound = true;
            using (var joined = Curve.CreateBooleanRegions(borders, plane, given, true, fine))
            for (var i = 0; i < (joined?.RegionCount ?? 0); i++)
            {
                var loops = joined!.RegionCurves(i); var made = loops.All(l => IsSound(l, fine)) ? Brep.CreatePlanarBreps(loops, fine) ?? [] : [];
                faces.AddRange(made); sound &= made.Length == 1 && made[0].Loops.Count == loops.Length; foreach (var loop in loops) loop.Dispose();
            }
            var result = faces.ConvertAll(f => (Face: f, Areas: given.Where(p => SectionGeometry.Contains(f, p, tolerance)).SelectMany(Covering).Distinct().Order().ToArray()));
            // What is cut must be in the result, and nothing else, apart from gaps that are too thin for Rhino.
            bool IsRight(Point3d p) => faces.Any(f => SectionGeometry.Contains(f, p, tolerance)) ? Enumerable.Range(0, areas.Count).Any(k => boxes[k].Contains(p) && areas[k].ClosestPoint(p).DistanceTo(p) <= fine) : Covering(p).Length == 0;
            var wrong = places.Where(p => !IsRight(p)).ToArray(); if (sound && wrong.Length == 0 && result.SelectMany(r => r.Areas).Distinct().Count() == areas.Count) return result;
            // Where something is missing, Rhino left out a cell. It gets that place as well next time.
            missing.AddRange(wrong.Where(p => Covering(p).Length > 0)); foreach (var face in faces) face.Dispose(); fine *= .5;
        }
        throw new SectionFailure("Style-compatible region union failed.", reusable: false);
    }

    private static bool IsSound(Curve loop, double tolerance)
    {
        if (!loop.IsValid || !loop.IsClosed) return false;
        using (SectionGeometry.CurveIntersectionGate.Enter()) { using var self = Intersection.CurveSelf(loop, tolerance); return self is null || self.Count == 0; }
    }

    /// <summary>A place on every piece of a border, and the way to its sides. Not in the middle: in brickwork the next joint begins there.</summary>
    private static List<(Point3d At, Vector3d Aside, double Length)> Sides(Curve loop, Plane plane)
    {
        var sides = new List<(Point3d, Vector3d, double)>();
        foreach (var piece in loop.DuplicateSegments()) using (piece) if (piece.NormalizedLengthParameter(.41, out var t)) sides.Add((piece.PointAt(t), Vector3d.CrossProduct(plane.ZAxis, piece.TangentAt(t)), piece.GetLength()));
        return sides;
    }

    /// <summary>A place in the face well away from its border, or as far away as a few lines across it show, and how far that is.</summary>
    private static (Point3d Inside, double Room) Inside(Brep face, Curve[] loops, Plane plane, double tolerance)
    {
        var (inside, room) = (Point3d.Unset, 0d); var box = face.GetBoundingBox(plane);
        foreach (var part in new[] { .5, .3, .7, .1, .9 })
        foreach (var (along, normal) in new[] { (plane.XAxis, plane.YAxis), (plane.YAxis, plane.XAxis) })
        {
            var from = plane.PointAt(box.Min.X + part * (box.Max.X - box.Min.X), box.Min.Y + part * (box.Max.Y - box.Min.Y)); var at = new List<double>();
            foreach (var loop in loops)
            {
                using var hits = Intersection.CurvePlane(loop, new Plane(from, normal), .1 * tolerance); if (hits is null) continue;
                foreach (var hit in hits) { at.Add((hit.PointA - from) * along); if (hit.IsOverlap) at.Add((hit.PointA2 - from) * along); }
            }
            at.Sort();
            for (var i = 1; i < at.Count; i++)
            {
                var p = from + .5 * (at[i - 1] + at[i]) * along; if (at[i] - at[i - 1] <= 2 * room || !SectionGeometry.Contains(face, p, tolerance)) continue;
                var near = loops.Min(l => l.ClosestPoint(p, out var t) ? l.PointAt(t).DistanceTo(p) : 0); if (near > room) (inside, room) = (p, near);
            }
            if (room > 4 * tolerance) return (inside, room);
        }
        return (inside, room);
    }
}
