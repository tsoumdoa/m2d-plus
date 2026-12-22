using M2DPlus.Core.Sections;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;

namespace M2DPlus.Rhino.Sections;

internal static class SectionGeometry
{
    /// <summary>
    /// Rhino's curve-curve intersection is not repeatable when two threads run it at the same time: on Rhino 8.36
    /// a closed edge tested against itself lost part of its overlap in 15 % of concurrent calls and in none of the
    /// serial ones. Every curve-curve, self-intersection and loop-relationship call in the section code holds this gate.
    /// </summary>
    internal static readonly SectionIntersectionGate CurveIntersectionGate = new();

    public static void Validate(SectionRequest request)
    {
        if (!request.Plane.IsValid || !double.IsFinite(request.Tolerance) || request.Tolerance <= 0 ||
            !double.IsFinite(request.AngleTolerance) || request.AngleTolerance <= 0 || request.AngleTolerance >= Math.PI)
            throw new ArgumentException("A valid plane and positive finite tolerances are required.");
        if (!Enum.IsDefined(request.Cuts) || !Enum.IsDefined(request.Hatch)) throw new ArgumentException("Unknown section option.");
        if (request.Crop is { } crop && (!crop.IsValid || crop.Width <= request.Tolerance || crop.Height <= request.Tolerance ||
            Math.Abs(request.Plane.DistanceTo(crop.Plane.Origin)) > request.Tolerance ||
            Vector3d.CrossProduct(request.Plane.Normal, crop.Plane.Normal).Length > Math.Sin(request.AngleTolerance)))
            throw new ArgumentException("Crop must be a nondegenerate rectangle on the cut plane.");
    }

    public static Brep Convert(GeometryBase source, double tolerance, bool validate = true)
    {
        Brep? copy;
        switch (source)
        {
            case Brep brep: copy = brep.DuplicateBrep(); break;
            case Extrusion extrusion: copy = extrusion.ToBrep(); break;
            case Mesh mesh:
                if (!mesh.IsValid || !mesh.IsManifold()) throw new SectionFailure("Non-manifold or invalid mesh.", reusable: true);
                if (!mesh.GetSelfIntersections(tolerance, out var perforations, true, out var overlaps,
                    false, out var overlapMesh, null, CancellationToken.None, null))
                    throw new SectionFailure("Mesh self-intersection check failed.", reusable: false);
                overlapMesh?.Dispose();
                if (perforations is { Length: > 0 } || overlaps is { Length: > 0 }) throw new SectionFailure("Self-intersecting mesh.", reusable: true);
                // Exact polyhedral conversion, rather than contour stitching plus a guessed mesh cap.
                copy = Brep.CreateFromMesh(mesh, true);
                break;
            default: throw new SectionFailure("Expected Brep, Extrusion or Mesh; convert SubD to an owned Brep before calling.", reusable: true);
        }
        if (copy is null) throw new SectionFailure("Geometry conversion failed.", reusable: false);
        if (!copy.IsValid || !copy.IsManifold) { copy.Dispose(); throw new SectionFailure("Invalid or non-manifold Brep.", reusable: true); }
        if (copy.IsSolid && copy.SolidOrientation == BrepSolidOrientation.Inward) copy.Flip();
        if (!validate) return copy;
        try { ValidateFaceIntersections(copy, tolerance); }
        catch { copy.Dispose(); throw; }
        return copy;
    }

    /// <summary>
    /// A source's self-intersection verdict in the requested slabs (or whole source when null): "" means admitted,
    /// anything else is the failure message. A source with a
    /// canonical shape takes the scene's verdict for that shape; any other source is checked on its own geometry.
    /// Call from one thread at a time: Rhino's curve overlap search is not repeatable under concurrent calls.
    /// </summary>
    internal static string Verdict(SectionSource source, double tolerance, SectionVerdictCache verdicts, SectionValidation? validation = null,
        SectionIntersectionCache? intersections = null)
    {
        if (source.Canonical is { } canonical) return verdicts.Verdict(canonical, tolerance, validation, intersections);
        try
        {
            using var copy = Convert(source.Geometry, tolerance, validate: false);
            ValidateFaceIntersections(copy, tolerance, verdicts, validation, intersections);
            return "";
        }
        catch (SectionFailure ex) { return ex.Message; }
    }

    /// <summary>The verdict of a definition-local shape, at instance scale; validation planes use that scaled local frame.</summary>
    internal static string CanonicalVerdict(SectionCanonical canonical, double tolerance, SectionVerdictCache? verdicts = null,
        SectionValidation? validation = null, SectionIntersectionCache? intersections = null)
    {
        try
        {
            using var local = canonical.CopyLocal();
            if (canonical.Scale != 1 && !local.Transform(Transform.Scale(Point3d.Origin, canonical.Scale)))
                throw new SectionFailure("Definition geometry could not be scaled for validation.", reusable: false);
            using var brep = Convert(local, tolerance, validate: false);
            ValidateFaceIntersections(brep, tolerance, verdicts, validation, intersections);
            return "";
        }
        catch (SectionFailure ex) { return ex.Message; }
    }

    internal static void ValidateFaceIntersections(Brep brep, double tolerance, SectionVerdictCache? verdicts = null,
        SectionValidation? validation = null, SectionIntersectionCache? intersections = null)
    {
        // Native face/edge intersections lose shared-edge overlaps at survey coordinates.
        // Their continuous topology fallback then subdivides a long edge down to tolerance.
        // Validate an owned rigid translation instead; never move published/trim geometry.
        using var local = SectionCoordinates.ValidationCopy(brep, tolerance);
        var centre = brep.GetBoundingBox(true).Center;
        validation = validation?.Transform(Transform.Translation(-centre.X, -centre.Y, -centre.Z));
        if (verdicts is null) ValidateLocalFaceIntersections(local, tolerance, validation, intersections);
        else
        {
            var verdict = verdicts.LocalVerdict(local, tolerance, () =>
            {
                try { ValidateLocalFaceIntersections(local, tolerance, validation, intersections); return ""; }
                catch (SectionFailure ex) { return ex.Message; }
            }, validation);
            if (verdict.Length != 0) throw new SectionFailure(verdict, reusable: true);
        }
    }

    private static void ValidateLocalFaceIntersections(Brep brep, double tolerance, SectionValidation? validation,
        SectionIntersectionCache? intersections = null)
    {
        validation = validation?.WithBounds(brep.GetBoundingBox(true));
        using var sections = new SlabOverlapGuard(validation, brep.GetBoundingBox(true), tolerance);
        var boxes = brep.Faces.Select(f => f.GetBoundingBox(true)).ToArray();
        var touches = boxes.Select(b => validation?.Touches(b) ?? 3).ToArray();
        for (var i = 0; i < brep.Faces.Count; i++)
        for (var j = i + 1; j < brep.Faces.Count; j++)
        {
            if ((touches[i] & touches[j]) == 0) continue;
            var box = boxes[i]; box.Inflate(tolerance);
            if (!BoundingBox.Intersection(box, boxes[j]).IsValid) continue;
            ValidateFacePair(brep.Faces[i], brep.Faces[j], tolerance, validation, sections, intersections);
        }
    }

    // Pair-level seam permits synthetic open patches and failure injection without
    // a runtime setting, cache-key variation or mutable process-wide test hook.
    internal static void ValidateFacePair(BrepFace a, BrepFace b, double tolerance, SectionValidation? validation,
        SlabOverlapGuard sections, SectionIntersectionCache? intersections = null)
    {
        var shared = a.Brep == b.Brep ? a.AdjacentEdges().Intersect(b.AdjacentEdges()).Select(k => (Curve)a.Brep.Edges[k]).ToArray() : [];
        var aVertices = a.Loops.SelectMany(l => l.Trims).SelectMany(t => new[] { t.StartVertex.Location, t.EndVertex.Location }).ToArray();
        var bVertices = b.Loops.SelectMany(l => l.Trims).SelectMany(t => new[] { t.StartVertex.Location, t.EndVertex.Location }).ToArray();
        var sharedPoints = aVertices.Where(p => bVertices.Any(q => q.DistanceTo(p) <= tolerance)).ToArray();
        using var first = a.DuplicateFace(false); using var second = b.DuplicateFace(false);
        FacePairIntersections Compute()
        {
            var succeeded = Intersection.BrepBrep(first, second, tolerance, out var curves, out var points);
            return new(succeeded, curves, points);
        }
        var intersection = intersections?.Get(first, second, tolerance, Compute) ?? Compute();
        var success = intersection.Success; var curves = intersection.Curves; var points = intersection.Points;
        try
        {
            if (!success) throw new SectionFailure("Cannot validate face self-intersection relationships.", reusable: false);
            var excluded = false;
            void Check(SectionValidation? slabs)
            {
                foreach (var curve in curves)
                {
                    // An invalid native curve's bounds are untrusted: #73's handling only.
                    if (curve.IsValid && slabs?.Excludes(curve) == true) { excluded = true; continue; }
                    var intervals = EdgeProvenance.Split(curve, shared.Select(c => (c, EdgeOrigin.Original)), tolerance);
                    try
                    {
                        foreach (var e in intervals)
                        {
                            if (e.Origin != EdgeOrigin.None || e.Curve.GetLength() <= tolerance) continue;
                            var covered = CoveredBySharedTopology(e.Curve, shared, tolerance, slabs, out var portionExcluded);
                            excluded |= portionExcluded;
                            if (!covered)
                                throw new SectionFailure($"Self-intersecting Brep faces {a.FaceIndex}/{b.FaceIndex} away from their shared topology (tolerance={tolerance:G6}).", reusable: true);
                        }
                    }
                    finally { foreach (var interval in intervals) interval.Dispose(); }
                }
                foreach (var p in points)
                {
                    if (slabs?.Excludes(new BoundingBox(p, p)) == true) { excluded = true; continue; }
                    if (OnTrimmedFace(a, p, tolerance) && OnTrimmedFace(b, p, tolerance) &&
                        !sharedPoints.Any(q => q.DistanceTo(p) <= tolerance) &&
                        !shared.Any(e => e.ClosestPoint(p, out var t) && e.PointAt(t).DistanceTo(p) <= tolerance))
                        throw new SectionFailure($"Self-intersecting Brep faces {a.FaceIndex}/{b.FaceIndex} at an isolated point away from shared topology.", reusable: true);
                }
            }
            // A refusal from the native witnesses needs no guard: it cannot admit.
            Check(validation);
            if (excluded && !sections.Check(a, b, shared, sharedPoints))
            {
                // Exactly #73's pair rule: preserve native split attribution and
                // the <= tolerance interval skip, with no slab exclusions.
                try { Check(null); SectionWork.GuardFallback(true); }
                catch (SectionFailure ex)
                {
                    SectionWork.GuardFallback(false);
                    throw new SectionFailure(ex.Message + " Slab boundary guard unresolved; #73 pair check fallback.", ex.Reusable);
                }
            }
        }
        finally { intersection.Dispose(); }
    }

    private static bool OnTrimmedFace(BrepFace face, Point3d point, double tolerance) =>
        face.ClosestPoint(point, out var u, out var v) && face.PointAt(u, v).DistanceTo(point) <= tolerance &&
        face.IsPointOnFace(u, v) != PointFaceRelation.Exterior;

    // Native overlap events can omit a split rim, or part of a closed rim. A box enclosing
    // a subcurve inside a tolerance ball about a point ON a shared edge proves the whole
    // subcurve is on shared topology. Samples alone cannot prove this. Adjacent edges may
    // supply different witnesses. Budget exhaustion always rejects, never accepts.
    internal static bool CoveredBySharedTopology(Curve curve, Curve[] shared, double tolerance, SectionValidation? validation = null)
        => CoveredBySharedTopology(curve, shared, tolerance, validation, out _);

    internal static bool CoveredBySharedTopology(Curve curve, Curve[] shared, double tolerance, SectionValidation? validation, out bool excluded)
        => CoveredBySharedTopology(curve, shared, tolerance, validation, out excluded, out _);

    // `remote` distinguishes positive evidence (a piece whose start lies off every
    // shared edge) from an inconclusive proof (budget, depth, invalid box, failed trim).
    internal static bool CoveredBySharedTopology(Curve curve, Curve[] shared, double tolerance, SectionValidation? validation,
        out bool excluded, out bool remote)
    {
        var omitted = false;
        var offTopology = false;
        excluded = false;
        remote = false;
        if (shared.Length == 0 && validation is null) { remote = true; return false; }
        var budget = 262144;
        bool Cover(Curve piece, int depth)
        {
            if (--budget < 0) return false;
            var box = piece.GetBoundingBox(true);
            if (!box.IsValid) return false;
            // Continuous proof: discard only a complete enclosing box outside
            // both slabs. No curve/plane split or sample is trusted for exclusion.
            if (validation?.Excludes(piece) == true) { omitted = true; return true; }
            var p = piece.PointAtStart;
            var roundoff = 256 * 2.2204460492503131e-16 * Math.Max(1,
                Math.Max(box.Min.DistanceTo(Point3d.Origin), box.Max.DistanceTo(Point3d.Origin)));
            var near = false;
            foreach (var edge in shared)
            {
                if (!edge.ClosestPoint(p, out var t)) continue;
                var witness = edge.PointAt(t);
                if (p.DistanceTo(witness) + roundoff > tolerance) continue;
                near = true;
                if (box.GetCorners().All(c => c.DistanceTo(witness) + roundoff <= tolerance)) return true;
            }
            // A remote start point cannot reject a curve spanning a slab: split
            // its entire parameter domain, retaining ambiguous/boundary portions.
            // The shared-topology proof tree is unchanged wherever it could succeed.
            if (!near && (validation is null || validation.Contains(piece))) { offTopology = true; return false; }
            if (depth >= 32) return false;
            var middle = piece.Domain.Mid;
            using var left = piece.Trim(piece.Domain.Min, middle);
            using var right = piece.Trim(middle, piece.Domain.Max);
            return left is not null && right is not null && Cover(left, depth + 1) && Cover(right, depth + 1);
        }
        try { return Cover(curve, 0); }
        finally { excluded = omitted; remote = offTopology; SectionWork.Coverage(262144 - budget, budget < 0); }
    }

    // Keep enclosing void shells together. Disjoint material shells are classified separately.
    public static List<Brep> MaterialComponents(Brep source, double tolerance)
    {
        var shells = source.GetConnectedComponents();
        if (shells.Length == 0) return new() { source.DuplicateBrep() };
        if (shells.Length <= 1) return shells.ToList();
        try
        {
            var areas = shells.Select(b => Math.Abs(b.GetVolume())).ToArray();
            var contains = new bool[shells.Length, shells.Length];
            for (var i = 0; i < shells.Length; i++)
            for (var j = i + 1; j < shells.Length; j++)
            {
                if (!Intersection.BrepBrep(shells[i], shells[j], tolerance, out var curves, out var points))
                    throw new SectionFailure("Cannot validate disconnected shell relationships.", reusable: false);
                var intersects = curves.Length != 0 || points.Length != 0;
                foreach (var c in curves) c.Dispose();
                if (intersects) throw new SectionFailure("Intersecting disconnected shells are unsupported material topology.", reusable: true);
                if (shells[i].IsSolid && shells[j].Vertices.Count > 0)
                    contains[i, j] = ShellContains(shells[i], shells[j].Vertices[0].Location, tolerance);
                if (shells[j].IsSolid && shells[i].Vertices.Count > 0)
                    contains[j, i] = ShellContains(shells[j], shells[i].Vertices[0].Location, tolerance);
            }
            if (shells.Any(s => !s.IsSolid)) return shells.ToList();
            var nesting = RegionTopology.Nest(areas, (i, j) => contains[i, j]);
            foreach (var shell in nesting.Where(n => n.Parent.HasValue))
                if (shells[shell.Index].SolidOrientation == shells[shell.Parent!.Value].SolidOrientation)
                    throw new SectionFailure("Nested shells have equal material orientation; overlapping solids are not inferred voids.", reusable: true);
            var result = new List<Brep>();
            foreach (var outer in nesting.Where(n => !n.IsHole))
            {
                var b = shells[outer.Index].DuplicateBrep();
                foreach (var hole in nesting.Where(n => n.Parent == outer.Index)) b.Append(shells[hole.Index]);
                result.Add(b);
            }
            foreach (var shell in shells) shell.Dispose();
            return result;
        }
        catch { foreach (var shell in shells) shell.Dispose(); throw; }
    }

    private static bool ShellContains(Brep shell, Point3d point, double tolerance)
    {
        using var outward = shell.DuplicateBrep();
        if (outward.SolidOrientation == BrepSolidOrientation.Inward) outward.Flip();
        return outward.IsPointInside(point, tolerance, true);
    }

    /// <summary>Whether a Brep or a Brep face really meets a plane its tight box lies clear of. Tight boxes fall short of curved surfaces
    /// (a 500 mm sphere by up to 30 mm), so only an enclosing box, or else no intersection, confirms the clearance.</summary>
    internal static bool ReachesPlane(GeometryBase shape, Plane plane, double tolerance)
    {
        var distances = shape.GetBoundingBox(false).GetCorners().Select(plane.DistanceTo).ToArray();
        if (distances.All(d => d > tolerance) || distances.All(d => d < -tolerance)) return false;
        using var single = (shape as BrepFace)?.DuplicateFace(false);
        if (!Intersection.BrepPlane(single ?? (Brep)shape, plane, tolerance, out var curves, out _)) Services.ReuseScope.Failed();
        var reaches = false;
        foreach (var curve in curves ?? []) { reaches |= curve.GetLength() > tolerance; curve.Dispose(); }
        return reaches;
    }

    /// <summary>Starts the certificate of a body kept or left out whole although a sliver of it crosses the plane.</summary>
    internal const string Grazing = "A curved sliver crosses the plane but cannot be certified; not trimmed. ";

    public static ComponentClassification Classify(string id, int index, Brep brep, SectionRequest request,
        out StableSectionCertificate.Evidence? evidence)
    {
        evidence = null;
        var plane = request.Plane;
        var transform = Transform.PlaneToPlane(plane, Plane.WorldXY);
        var bounds = brep.GetBoundingBox(transform);
        var worldBounds = brep.GetBoundingBox(true);
        var coordinateScale = new[] { 1d, bounds.Min.MaximumCoordinate, bounds.Max.MaximumCoordinate,
            worldBounds.Min.MaximumCoordinate, worldBounds.Max.MaximumCoordinate, plane.Origin.MaximumCoordinate }.Max();
        var roundoff = 64 * 2.2204460492503131e-16 * coordinateScale;
        // Test linear geometry at floating-point error scale, not a smaller invented modelling tolerance.
        var polyhedral = brep.Faces.All(f => f.IsPlanar(roundoff)) && brep.Edges.All(e => e.IsLinear(roundoff));
        var distances = brep.Vertices.Select(v => plane.DistanceTo(v.Location)).ToArray();
        var min = polyhedral && distances.Length > 0 ? distances.Min() : bounds.Min.Z;
        var max = polyhedral && distances.Length > 0 ? distances.Max() : bounds.Max.Z;
        var status = SectionPolicy.Classify(min, max, request.Tolerance, polyhedral, roundoff);
        var boxed = status;
        // Solids only: without a certificate a graze too thin to trim could cost an open surface all its lines.
        if (!polyhedral && brep.IsSolid && status is (SectionStatus.Behind or SectionStatus.InFront) && ReachesPlane(brep, plane, request.Tolerance))
            status = SectionStatus.Crossing;
        // Conservative curved bounds can prove a one-sided contact without
        // proving exact extrema. An actual planar face on the requested plane
        // supplies contact truth; no tolerance-sized gap is silently snapped.
        if (status == SectionStatus.Uncertain &&
            (max <= roundoff && min < -request.Tolerance || min >= -roundoff && max > request.Tolerance) &&
            brep.Faces.Any(f => f.TryGetPlane(out var support, roundoff) &&
                Math.Abs(plane.DistanceTo(support.Origin)) <= roundoff &&
                Vector3d.CrossProduct(support.Normal, plane.Normal).Length <= 64 * 2.2204460492503131e-16))
            return new(id, index, SectionStatus.Contact, min, max, "Conservative one-sided bound and exact planar contact face; no material cut.");
        if (status == SectionStatus.Crossing && !polyhedral)
        {
            var analytic = distances.Any(d => d < -request.Tolerance) && distances.Any(d => d > request.Tolerance) &&
                brep.Faces.All(f => f.IsPlanar(request.Tolerance) || f.IsCylinder(request.Tolerance));
            if (!analytic && brep.IsSolid)
            {
                var certified = StableSectionCertificate.Try(brep, request, out var reason, out evidence);
                // Refusing a body for a sliver its tight box does not even show would lose far more than the sliver.
                if (!certified && boxed != SectionStatus.Crossing && boxed != SectionStatus.Uncertain) return new(id, index, boxed, min, max, Grazing + reason);
                return new(id, index, certified ? SectionStatus.Crossing : SectionStatus.Uncertain, min, max, reason);
            }
            if (!analytic && !brep.IsSolid)
            {
                // Open geometry may expose an outline, never a material region or fill.
                var outlines = Intersections(brep, plane, request.Tolerance);
                try { status = outlines.Any(c => c.GetLength() > request.Tolerance) ? SectionStatus.Crossing : SectionStatus.Uncertain; }
                finally { foreach (var outline in outlines) outline.Dispose(); }
            }
        }
        return new(id, index, status, min, max, polyhedral ? "Linear-face extrema; validate transverse loops and trim/cap before fill."
            : "Conservative bounds and actual vertex witnesses; analytic-face and trim/cap validation required.");
    }

    public static Curve[] Intersections(Brep source, Plane plane, double tolerance)
    {
        if (!Intersection.BrepPlane(source, plane, tolerance, out var segments, out _))
        { Services.ReuseScope.Failed(); return Array.Empty<Curve>(); } // Preserve geometry semantics; failed execution is not reusable.
        try { return JoinIntersectionLoops(segments, plane, tolerance); }
        finally { foreach (var c in segments) c.Dispose(); }
    }

    internal static Curve[] JoinIntersectionLoops(Curve[] segments, Plane plane, double tolerance)
    {
        var loops = Curve.JoinCurves(segments, tolerance);
        try
        {
            foreach (var loop in loops)
            {
                // BrepPlane approximations can satisfy the model tolerance but fail the area
                // routine's stricter default planarity test. Preserve already measurable loops
                // byte for byte. Projection is allowed only after bounding deviation from the
                // requested plane, and all topology/winding/slab checks still run afterwards.
                using var mass = AreaMassProperties.Compute(loop);
                if (mass is not null || !loop.IsClosed) continue;
                if (!loop.IsInPlane(plane, tolerance))
                    throw new SectionFailure("Intersection loop cannot be placed on its cut plane within tolerance.", reusable: true);
                if (!loop.Transform(Transform.PlanarProjection(plane)))
                    throw new SectionFailure("Intersection loop cannot be placed on its cut plane within tolerance.", reusable: false);
            }
            return loops;
        }
        catch { foreach (var loop in loops) loop.Dispose(); throw; }
    }

    public static double Area(Brep region)
    {
        using var mass = AreaMassProperties.Compute(region);
        return mass?.Area ?? throw new SectionFailure("Area calculation failed.", reusable: false);
    }

    public static Point3d Interior(Brep region, double tolerance)
    {
        var meshes = Mesh.CreateFromBrep(region, MeshingParameters.FastRenderMesh);
        try
        {
            foreach (var mesh in meshes)
            foreach (var face in mesh.Faces)
            {
                var a = (Point3d)mesh.Vertices[face.A]; var b = (Point3d)mesh.Vertices[face.B]; var c = (Point3d)mesh.Vertices[face.C];
                var p = new Point3d((a.X + b.X + c.X) / 3, (a.Y + b.Y + c.Y) / 3, (a.Z + b.Z + c.Z) / 3);
                if (region.Faces[0].ClosestPoint(p, out var u, out var v) &&
                    region.Faces[0].PointAt(u, v).DistanceTo(p) <= tolerance &&
                    region.Faces[0].IsPointOnFace(u, v) == PointFaceRelation.Interior) return p;
            }
        }
        finally { foreach (var mesh in meshes) mesh.Dispose(); }
        throw new SectionFailure("Cannot certify an interior point on the trimmed region.", reusable: true);
    }

    public static bool Contains(Brep region, Point3d point, double tolerance) => region.Faces[0].ClosestPoint(point, out var u, out var v) &&
        region.Faces[0].PointAt(u, v).DistanceTo(point) <= tolerance &&
        region.Faces[0].IsPointOnFace(u, v) == PointFaceRelation.Interior;

    public static List<Brep> PlanarRegions(IReadOnlyList<Curve> loops, SectionRequest request)
    {
        var areas = new List<double>();
        foreach (var loop in loops)
        {
            if (!loop.IsValid || !loop.IsClosed || !loop.IsInPlane(request.Plane, request.Tolerance))
                throw new SectionFailure("Intersection is not a valid closed planar loop.", reusable: true);
            int selfIntersections;
            using (CurveIntersectionGate.Enter()) { using var self = Intersection.CurveSelf(loop, request.Tolerance); selfIntersections = self.Count; }
            using var mass = AreaMassProperties.Compute(loop);
            if (mass is null) throw new SectionFailure("Self-intersecting or degenerate section loop.", reusable: false);
            if (selfIntersections != 0 || mass.Area <= request.Tolerance * request.Tolerance)
                throw new SectionFailure("Self-intersecting or degenerate section loop.", reusable: true);
            areas.Add(mass.Area);
        }
        var contains = new bool[loops.Count, loops.Count];
        for (var i = 0; i < loops.Count; i++)
        for (var j = i + 1; j < loops.Count; j++)
        {
            RegionContainment relation;
            using (CurveIntersectionGate.Enter()) relation = Curve.PlanarClosedCurveRelationship(loops[i], loops[j], request.Plane, request.Tolerance);
            if (relation == RegionContainment.MutualIntersection) throw new SectionFailure("Section loops intersect or touch ambiguously.", reusable: true);
            contains[i, j] = relation == RegionContainment.BInsideA;
            contains[j, i] = relation == RegionContainment.AInsideB;
        }
        var nesting = RegionTopology.Nest(areas, (i, j) => contains[i, j]);
        var expected = nesting.Sum(n => n.IsHole ? -areas[n.Index] : areas[n.Index]);
        return CompletePlanarRegions(Brep.CreatePlanarBreps(loops, request.Tolerance), expected, request.Tolerance);
    }

    // A missing native result is an execution failure. A completed result rejected by
    // geometry verification is a deterministic source refusal (including an empty result).
    internal static List<Brep> CompletePlanarRegions(IEnumerable<Brep>? completed, double expected, double tolerance)
    {
        var regions = completed?.ToList() ?? throw new SectionFailure("Planar region creation failed.", reusable: false);
        if (regions.Count == 0 || Math.Abs(regions.Sum(Area) - expected) > AreaError(expected, tolerance))
        { foreach (var region in regions) region.Dispose(); throw new SectionFailure("Region nesting/area conservation failed.", reusable: true); }
        return regions;
    }

    public static double AreaError(double area, double tolerance) => Math.Max(tolerance * tolerance * 16, Math.Abs(area) * 1e-6);
}

/// <summary>Every origin declares source/domain refusal or execution failure explicitly;
/// their typed outcome survives swallowed diagnostics and scene-local verdict lookups.</summary>
internal sealed class SectionFailure : Exception
{
    internal bool Reusable { get; }
    internal SectionFailure(string message, bool reusable) : base(message)
    { Reusable = reusable; if (!reusable) Services.ReuseScope.Failed(); }
}
