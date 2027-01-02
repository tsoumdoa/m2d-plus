using System.Runtime.InteropServices;
using M2DPlus.Core.Experimental.SurfaceMeshing;

namespace M2DPlus.Core.Experimental.IntervalVisibility;

/// <summary>When an edge is drawn. Where only one of its faces is seen it always is.</summary>
public enum EdgeKind : byte
{
    /// <summary>Always: faces meet at an angle, or one of them ends here.</summary>
    Sharp,
    /// <summary>With <c>tangents</c>: one face runs into another.</summary>
    Smooth,
    /// <summary>With <c>seams</c>: a round face meets itself.</summary>
    Seam
}

/// <param name="First">Its first triangle.</param>
/// <param name="Round">Its triangles stand for a bent surface. Those of a mesh object are the object itself.</param>
/// <param name="Data">A round face itself. Null for a flat one, and where only the triangles are known.</param>
/// <param name="Mesh">With it, where its triangles lie on it: in the order they have here, and the same way round. Those without area are all
/// among <see cref="FaceMesh.AtPoles"/>. Without <see cref="FaceMesh.Points"/>, which are corners of the object.</param>
/// <param name="Turned">The face looks the other way than its surface.</param>
public sealed record ShapeFace(int First, int Count, bool Round, FaceData? Data = null, FaceMesh? Mesh = null, bool Turned = false)
{
    internal long Bytes => 64 + (Data is null ? 0 : Cost(Data)) + (Mesh is null ? 0 : 200 + 8L * (Mesh.Parameters.Length + Mesh.OnTrim.Length) + 4L * (Mesh.Triangles.Length + Mesh.Trims.Length + Mesh.AtPoles.Length));
    private static long Cost(FaceData f) => 300 + 8L * (f.Surface.KnotsU.Length + f.Surface.KnotsV.Length + f.Surface.Points.Length) + f.Loops.Sum(l => 24 + l.Sum(t => 140 + 8L * (t.Curve.Knots.Length + t.Curve.Points.Length)));
}

/// <param name="Chain">The corners along the edge.</param>
/// <param name="Sides">For each stretch of the chain a side of a triangle that runs along it, or -1. Empty when the triangles do not share the chain.</param>
/// <param name="At">Where each corner of the chain lies on the curve.</param>
/// <param name="Curve">The edge itself, when it is not straight.</param>
/// <param name="FaceA">The faces beside it, or -1.</param>
/// <param name="Off">How far the edge may lie from the triangles of its own faces.</param>
public sealed record ShapeEdge(int[] Chain, int[] Sides, double[] At, CurveData? Curve, EdgeKind Kind, int FaceA, int FaceB, double Off = 0);

/// <summary>
/// One object as M2D+ draws it, made once and kept until the object changes: triangles with shared corners, which of them meet, which
/// way is out, and its edges. Nothing here depends on a view, or on where a block places the object.
/// A curve is an object with one edge and no faces. A point has only a corner.
/// </summary>
public sealed class ObjectShape
{
    /// <summary>x, y, z of every corner.</summary>
    public double[] Points { get; private set; } = [];
    /// <summary>Three corners per triangle, anticlockwise seen from outside when <see cref="Closed"/>.</summary>
    public int[] Corners { get; private set; } = [];
    /// <summary>The same side in the neighbour, for side 3 t + k from corner k to the next. -1 where there is none.</summary>
    public int[] Twins { get; private set; } = [];
    public int[] FaceOf { get; private set; } = [];
    /// <summary>For each face the number of its part. Faces that meet at an edge belong to one part.</summary>
    public int[] PartOf { get; private set; } = [];
    /// <summary>For each part whether what a plane cuts of it is material.</summary>
    public bool[] Solid { get; private set; } = [];
    /// <summary>For a part that is a hollow the one around it, and for every other part itself.</summary>
    public int[] BodyOf { get; private set; } = [];
    /// <summary>Every edge joins two faces, and out is known everywhere. A few triangles may still miss a neighbour, where the mesher left
    /// out one without any width.</summary>
    public bool Closed { get; private set; }
    /// <summary>A mesh object. Its triangles are the object itself, and those of one face need not lie in one plane.</summary>
    public bool IsMesh { get; private set; }
    public ShapeFace[] Faces { get; private set; } = [];
    public ShapeEdge[] Edges { get; private set; } = [];
    public double X0 { get; private set; } = double.MaxValue;
    public double Y0 { get; private set; } = double.MaxValue;
    public double Z0 { get; private set; } = double.MaxValue;
    public double X1 { get; private set; } = double.MinValue;
    public double Y1 { get; private set; } = double.MinValue;
    public double Z1 { get; private set; } = double.MinValue;
    /// <summary>What keeping it costs.</summary>
    public long Bytes { get; private set; }
    public int Triangles => FaceOf.Length;

    private ObjectShape() { }

    /// <summary>A point.</summary>
    public static ObjectShape Of(double x, double y, double z) { var shape = new ObjectShape { Points = [x, y, z] }; shape.Measure(); return shape; }

    /// <param name="mesh">The triangles of <paramref name="body"/>, without a failure.</param>
    /// <param name="angle">Faces that meet at less than this, in radians, run into each other.</param>
    public static ObjectShape Of(BodyData body, BodyMesh mesh, double angle)
    {
        if (mesh.Failure is not null) throw new ArgumentException(mesh.Failure, nameof(mesh));
        var shape = new ObjectShape(); var points = new List<double>();
        var chains = Chains(mesh, points); var maps = SharedCorners(body, mesh, chains, points);
        shape.Fill(points, [.. mesh.Faces.Select(f => f.Triangles)], maps, out _);
        var uses = new (int A, int B, int Count)[chains.Length]; Array.Fill(uses, (-1, -1, 0));
        for (var f = 0; f < body.Faces.Length; f++)
            foreach (var loop in body.Faces[f].Loops) foreach (var trim in loop)
                if (trim.Edge >= 0) { ref var u = ref uses[trim.Edge]; if (u.Count == 0) u.A = f; else if (u.Count == 1) u.B = f; u.Count++; }
        var sides = shape.FindTwins(out _);
        shape.Closed = shape.Triangles > 0 && Array.TrueForAll(uses, u => u.Count == 2);
        var open = Enumerable.Range(0, body.Faces.Length).Where(f => body.Faces[f].Loops.Any(l => l.Any(t => t.Edge >= 0 && uses[t.Edge].Count != 2)));
        var flipped = shape.Orient(uses.Select(u => (u.A, u.B)), open);
        for (var f = 0; f < maps.Length; f++)
            if (mesh.Faces[f] is { Parameters.Length: > 0 } own) shape.Faces[f] = shape.Faces[f] with { Round = true, Data = body.Faces[f], Mesh = AsHere(own, maps[f], flipped[f]), Turned = flipped[f] };
        shape.Edges = new ShapeEdge[chains.Length]; SurfaceEvaluator one = new(Effort.Uncounted()), other = new(Effort.Uncounted());
        for (var e = 0; e < chains.Length; e++)
        {
            var along = shape.Along(chains[e], sides, flipped); var (a, b, count) = uses[e]; var curve = body.Edges[e].Curve;
            shape.Edges[e] = new(chains[e], along, mesh.Edges[e].At, Bends(curve) ? curve : null, shape.Kind(chains[e], along, count, a == b, angle, one, other), a, b);
        }
        shape.Measure();
        return shape;
    }

    /// <summary>From another mesher, which shares no points between the faces and the edges.</summary>
    /// <param name="faces">The points and triangles of each face, and whether it is bent.</param>
    /// <param name="edges">Each edge on its own curve.</param>
    /// <param name="solid">The object encloses space.</param>
    public static ObjectShape Of(IReadOnlyList<(double[] Points, int[] Triangles, bool Round)> faces,
        IReadOnlyList<(EdgePoints Points, CurveData? Curve, EdgeKind Kind, int FaceA, int FaceB, double Off)> edges, bool solid)
    {
        var shape = new ObjectShape(); var points = new List<double>(); var known = new Dictionary<(double, double, double), int>();
        // Faces that meet usually have the very same points there.
        var maps = faces.Select(f => Enumerable.Range(0, f.Points.Length / 3).Select(i => Shared(f.Points.AsSpan(3 * i, 3), known, points)).ToArray()).ToArray();
        shape.Fill(points, [.. faces.Select(f => f.Triangles)], maps, out _); for (var f = 0; f < maps.Length; f++) shape.Faces[f] = shape.Faces[f] with { Round = faces[f].Round };
        shape.FindTwins(out _); shape.Closed = solid && shape.Triangles > 0 && Array.TrueForAll(shape.Twins, t => t >= 0);
        shape.Orient(edges.Select(e => (e.FaceA, e.FaceB)), solid ? [] : Enumerable.Range(0, faces.Count));
        shape.Edges = [.. edges.Select(e => new ShapeEdge(Enumerable.Range(0, e.Points.At.Length).Select(i => Add(e.Points.Points.AsSpan(3 * i, 3), points)).ToArray(), [], e.Points.At,
            e.Curve is { } c && Bends(c) ? c : null, e.Kind, e.FaceA, e.FaceB, e.Off))];
        shape.Points = [.. points]; shape.Measure();
        return shape;
    }

    /// <summary>A mesh object. As in Rhino there is an edge where neighbours do not share their vertices. Where they do, and where they lie in one
    /// plane, they are one face.</summary>
    /// <param name="points">x, y, z of every vertex. Those at one place are one corner.</param>
    /// <param name="triangles">Three vertices each.</param>
    /// <param name="angle">Neighbours at less than this, in radians, lie in one plane.</param>
    public static ObjectShape Of(double[] points, int[] triangles, double angle)
    {
        var shape = new ObjectShape { IsMesh = true }; var corners = new List<double>(points.Length); var known = new Dictionary<(double, double, double), int>(points.Length / 3);
        var map = new int[points.Length / 3]; for (var i = 0; i < map.Length; i++) map[i] = Shared(points.AsSpan(3 * i, 3), known, corners);
        shape.Fill(corners, [triangles], [map], out var vertices); shape.FindTwins(out var crowded);
        var stretches = shape.Split(vertices, Math.Cos(angle), crowded, out var open); var sides = shape.FindTwins(out _);
        shape.Closed = shape.Triangles > 0 && open.Count == 0; var flipped = shape.Orient([], open);
        shape.Edges = [.. Joined(stretches).Select(line =>
        {
            var at = new double[line.Corners.Length]; var p = new double[4 * at.Length]; for (var i = 0; i < at.Length; i++) { at[i] = i; shape.Points.AsSpan(3 * line.Corners[i], 3).CopyTo(p.AsSpan(4 * i)); p[4 * i + 3] = 1; }
            var curve = new CurveData(3, 1, at, p); return new ShapeEdge(line.Corners, shape.Along(line.Corners, sides, flipped), at, Bends(curve) ? curve : null, EdgeKind.Sharp, line.FaceA, line.FaceB);
        })];
        shape.Measure();
        return shape;
    }

    /// <summary>Puts the triangles of a mesh into faces, all those of one the way round that most of it is given.</summary>
    /// <param name="vertices">That of each corner of each triangle.</param>
    /// <param name="crowded">Sides of more than two triangles.</param>
    /// <param name="open">The faces with such a side or one that has no other triangle, and those with a twist, which cannot all be the same way round.</param>
    /// <returns>The sides where a face ends, with the faces there.</returns>
    private List<(int From, int To, int FaceA, int FaceB)> Split(List<int> vertices, double least, List<int> crowded, out HashSet<int> open)
    {
        var face = new int[Triangles]; Array.Fill(face, -1); var turned = new bool[face.Length]; var faces = new List<ShapeFace>(); var order = new List<int>(face.Length); var left = new Stack<int>(); var edges = new List<int>(); open = [];
        for (var t = 0; t < face.Length; t++)
        {
            if (face[t] >= 0) continue;
            var first = order.Count; face[t] = faces.Count; left.Push(t); var asGiven = 0.0;
            while (left.TryPop(out var at))
            {
                order.Add(at); asGiven += (turned[at] ? -1 : 1) * Normal(at).Length;
                for (var h = 3 * at; h < 3 * at + 3; h++)
                {
                    var g = Twins[h]; if (g < 0) open.Add(faces.Count); if (g < 0 || IsEdge(h, g)) { if (g < h) edges.Add(h); continue; }
                    var turn = turned[at] ^ Corners[h] == Corners[g]; var to = g / 3;
                    if (face[to] < 0) { face[to] = faces.Count; turned[to] = turn; left.Push(to); } else if (turned[to] != turn) open.Add(faces.Count);
                }
            }
            if (asGiven < 0) for (var i = first; i < order.Count; i++) turned[order[i]] ^= true;
            faces.Add(new(first, order.Count - first, false));
        }
        foreach (var h in crowded) open.Add(face[h / 3]);
        var stretches = edges.ConvertAll(h => (Corners[h], Corners[Next(h)], face[h / 3], Twins[h] < 0 ? -1 : face[Twins[h] / 3]));
        var corners = new int[Corners.Length];
        for (var i = 0; i < face.Length; i++) { var t = order[i]; FaceOf[i] = face[t]; for (var k = 0; k < 3; k++) corners[3 * i + k] = Corners[3 * t + (turned[t] && k > 0 ? 3 - k : k)]; }
        Corners = corners; Faces = [.. faces];
        return stretches;

        bool IsEdge(int h, int g)
        {
            var same = Corners[h] == Corners[g]; int a = Next(h), b = Next(g); // neighbours run along their common side in opposite directions, unless one is turned
            if (same ? vertices[h] == vertices[g] && vertices[a] == vertices[b] : vertices[h] == vertices[b] && vertices[a] == vertices[g]) return false;
            Vec n = Facet(h / 3), m = Facet(g / 3); return n != default && m != default && Vec.Dot(n, m) * (same ? -1 : 1) < least;
        }
    }

    /// <summary>Joins stretches that follow each other beside the same faces. A line ends where more than two meet.</summary>
    internal static List<(int[] Corners, int FaceA, int FaceB)> Joined(List<(int From, int To, int FaceA, int FaceB)> stretches)
    {
        var meet = new Dictionary<int, (int First, int Second, int Count)>(stretches.Count); var lines = new List<(int[], int, int)>(); var done = new bool[stretches.Count]; var line = new List<int>();
        for (var i = 0; i < stretches.Count; i++)
            foreach (var corner in new[] { stretches[i].From, stretches[i].To })
            { ref var m = ref CollectionsMarshal.GetValueRefOrAddDefault(meet, corner, out _); m = m.Count == 0 ? (i, -1, 1) : (m.First, i, m.Count + 1); }
        int Next(int corner, int i)
        {
            var (first, second, count) = meet[corner]; if (count != 2) return -1;
            var n = first == i ? second : first; var (s, o) = (stretches[i], stretches[n]); return s.FaceA == o.FaceA && s.FaceB == o.FaceB || s.FaceA == o.FaceB && s.FaceB == o.FaceA ? n : -1;
        }
        void Follow(int i, int corner)
        {
            var (_, _, a, b) = stretches[i]; line.Clear(); line.Add(corner);
            do { done[i] = true; corner = stretches[i].From == corner ? stretches[i].To : stretches[i].From; line.Add(corner); i = Next(corner, i); } while (i >= 0 && !done[i]);
            lines.Add(([.. line], a, b));
        }
        for (var i = 0; i < done.Length; i++) if (!done[i]) { if (Next(stretches[i].From, i) < 0) Follow(i, stretches[i].From); else if (Next(stretches[i].To, i) < 0) Follow(i, stretches[i].To); }
        for (var i = 0; i < done.Length; i++) if (!done[i]) Follow(i, stretches[i].From);
        return lines;
    }

    /// <summary>A curve whose control points all lie on one line is that line.</summary>
    private static bool Bends(CurveData c)
    {
        Vec At(int i) => new Vec(c.Points[4 * i], c.Points[4 * i + 1], c.Points[4 * i + 2]) * (1 / c.Points[4 * i + 3]);
        var from = At(0); var along = At(c.Count - 1) - from; var square = Vec.Dot(along, along);
        for (var i = 1; i < c.Count - 1; i++)
        {
            var step = At(i) - from; var t = Vec.Dot(step, along);
            if (!(square > 0) || Vec.Cross(step, along).Length > 1e-6 * square || t < 0 || t > square) return true;
        }
        return false;
    }

    private static int Add(ReadOnlySpan<double> p, List<double> points) { points.Add(p[0]); points.Add(p[1]); points.Add(p[2]); return points.Count / 3 - 1; }
    private static int Shared(ReadOnlySpan<double> p, Dictionary<(double, double, double), int> known, List<double> points)
    {
        ref var at = ref CollectionsMarshal.GetValueRefOrAddDefault(known, (p[0], p[1], p[2]), out var found);
        return found ? at : at = Add(p, points);
    }

    /// <summary>The corners along each edge. Its ends are also those of the edges it meets.</summary>
    private static int[][] Chains(BodyMesh mesh, List<double> points)
    {
        var chains = new int[mesh.Edges.Length][]; var ends = new Dictionary<(double, double, double), int>();
        for (var e = 0; e < chains.Length; e++)
        {
            var p = mesh.Edges[e].Points; var chain = chains[e] = new int[p.Length / 3];
            for (var i = 0; i < chain.Length; i++) chain[i] = i == 0 || i == chain.Length - 1 ? Shared(p.AsSpan(3 * i, 3), ends, points) : Add(p.AsSpan(3 * i, 3), points);
        }
        return chains;
    }

    /// <summary>For each face, which corner each of its points is. Those on its boundary belong to the edges.</summary>
    private static int[][] SharedCorners(BodyData body, BodyMesh mesh, int[][] chains, List<double> points)
    {
        var maps = new int[mesh.Faces.Length][];
        for (var f = 0; f < maps.Length; f++)
        {
            var face = mesh.Faces[f]; var map = maps[f] = new int[face.Points.Length / 3]; Array.Fill(map, -1); var number = 0;
            foreach (var loop in face.Trims.Length == 0 ? [] : body.Faces[f].Loops)
            {
                var before = Array.FindLast(loop, t => t.Edge >= 0);
                foreach (var trim in loop)
                {
                    int from = face.Trims[number], count = face.Trims[++number] - from;
                    // A trim without an edge is a pole: all of it is where the edge before it ends.
                    if (trim.Edge < 0) { if (before is not null) Array.Fill(map, chains[before.Edge][before.Reversed ? 0 : ^1], from, count); continue; }
                    var chain = chains[trim.Edge]; before = trim;
                    for (var i = 0; i < count; i++) map[from + i] = chain[trim.Reversed ? chain.Length - 1 - i : i];
                }
            }
            for (var i = 0; i < map.Length; i++) if (map[i] < 0) map[i] = Add(face.Points.AsSpan(3 * i, 3), points);
        }
        return maps;
    }

    /// <param name="local">For each corner of each triangle the point of its own face.</param>
    private void Fill(List<double> points, int[][] triangles, int[][] maps, out List<int> local)
    {
        var total = triangles.Sum(t => t.Length); var corners = new List<int>(total); var faceOf = new List<int>(total / 3); local = new(total); Faces = new ShapeFace[triangles.Length];
        for (var f = 0; f < Faces.Length; f++)
        {
            var own = triangles[f]; var map = maps[f]; var first = faceOf.Count;
            for (var i = 0; i < own.Length; i += 3)
            {
                int a = map[own[i]], b = map[own[i + 1]], c = map[own[i + 2]]; if (!HasArea(a, b, c)) continue;
                corners.Add(a); corners.Add(b); corners.Add(c); local.Add(own[i]); local.Add(own[i + 1]); local.Add(own[i + 2]); faceOf.Add(f);
            }
            Faces[f] = new(first, faceOf.Count - first, false);
        }
        Points = [.. points]; Corners = [.. corners]; FaceOf = [.. faceOf];
    }

    private static bool HasArea(int a, int b, int c) => a != b && b != c && c != a;

    /// <summary>The triangles of a face as <see cref="Fill"/> and <see cref="Turn"/> leave them.</summary>
    private static FaceMesh AsHere(FaceMesh mesh, int[] map, bool turned)
    {
        List<int> here = new(mesh.Triangles.Length), flat = new(mesh.AtPoles.Length);
        foreach (var triangles in (ReadOnlySpan<int[]>)[mesh.Triangles, mesh.AtPoles])
            for (var i = 0; i < triangles.Length; i += 3)
            {
                int a = triangles[i], b = triangles[i + (turned ? 2 : 1)], c = triangles[i + (turned ? 1 : 2)];
                var to = triangles == mesh.Triangles && HasArea(map[a], map[b], map[c]) ? here : flat; to.Add(a); to.Add(b); to.Add(c);
            }
        return mesh with { Points = [], Triangles = [.. here], AtPoles = [.. flat] };
    }

    private void Measure()
    {
        foreach (ref readonly var p in MemoryMarshal.Cast<double, Vec>(Points))
        { X0 = Math.Min(X0, p.X); X1 = Math.Max(X1, p.X); Y0 = Math.Min(Y0, p.Y); Y1 = Math.Max(Y1, p.Y); Z0 = Math.Min(Z0, p.Z); Z1 = Math.Max(Z1, p.Z); }
        Bytes = 200 + 8L * Points.Length + 4L * (Corners.Length + Twins.Length + FaceOf.Length + PartOf.Length + Solid.Length + BodyOf.Length) + Faces.Sum(f => f.Bytes) +
            Edges.Sum(e => 160L + 4L * (e.Chain.Length + e.Sides.Length) + 8L * (e.At.Length + (e.Curve is { } c ? c.Knots.Length + c.Points.Length : 0)));
    }

    /// <summary>Which triangles share a side.</summary>
    /// <param name="crowded">Sides that belong to more than two. The first two are twins, and the others have none.</param>
    private SideTable FindTwins(out List<int> crowded)
    {
        var table = new SideTable(Corners.Length); Twins = new int[Corners.Length]; Array.Fill(Twins, -1); crowded = [];
        for (var h = 0; h < Corners.Length; h++)
        {
            ref var first = ref table.At(Corners[h], Corners[Next(h)]);
            if (first < 0) first = h;
            else if (Twins[first] >= 0) crowded.Add(first);
            else { Twins[first] = h; Twins[h] = first; }
        }
        return table;
    }
    internal static int Next(int side) => side % 3 == 2 ? side - 2 : side + 1;

    /// <summary>Finds the parts, and turns their faces round so that neighbours look the same way, in a solid part out. A part inside another one is a
    /// hollow: its out is inwards.</summary>
    /// <param name="edges">The faces at each edge, or -1. Their triangles need not share all corners there.</param>
    /// <param name="open">Faces with a side where no other one begins. Their parts are not solid.</param>
    /// <returns>The faces that were turned.</returns>
    private bool[] Orient(IEnumerable<(int A, int B)> edges, IEnumerable<int> open)
    {
        // Triangles that look the same way run along their common side in opposite directions. Between two faces the longer part of their sides
        // decides, and the longest are followed first: a sliver can fold over itself.
        var turned = new Dictionary<(int A, int B), double>();
        void Meet(int a, int b, double by) { if (a >= 0 && b >= 0 && a != b) CollectionsMarshal.GetValueRefOrAddDefault(turned, (Math.Min(a, b), Math.Max(a, b)), out _) += by; }
        for (var h = 0; h < Twins.Length; h++) if (Twins[h] > h) Meet(FaceOf[h / 3], FaceOf[Twins[h] / 3], (Corner(h) - Corner(Next(h))).Length * (Corners[h] == Corners[Twins[h]] ? 1 : -1));
        foreach (var (a, b) in edges) Meet(a, b, 0);
        var next = new List<(int Face, double Turned)>?[Faces.Length]; foreach (var ((a, b), by) in turned) { (next[a] ??= []).Add((b, by)); (next[b] ??= []).Add((a, by)); }
        var flipped = new bool[Faces.Length]; PartOf = new int[Faces.Length]; Array.Fill(PartOf, -1); var parts = new List<List<int>>(); var left = new PriorityQueue<(int Face, bool Flipped), double>();
        for (var f = 0; f < Faces.Length; f++)
        {
            if (PartOf[f] >= 0) continue;
            left.Enqueue((f, false), 0); parts.Add([]);
            while (left.TryDequeue(out var at, out _))
            {
                if (PartOf[at.Face] >= 0) continue;
                PartOf[at.Face] = parts.Count - 1; parts[^1].Add(at.Face); flipped[at.Face] = at.Flipped;
                foreach (var (to, by) in next[at.Face] ?? []) if (PartOf[to] < 0) left.Enqueue((to, at.Flipped ^ by > 0), -Math.Abs(by));
            }
        }
        var (volume, asFirst) = (new double[parts.Count], new double[parts.Count]);
        for (var t = 0; t < FaceOf.Length; t++)
        {
            var (p, way) = (PartOf[FaceOf[t]], flipped[FaceOf[t]] ? -1 : 1); volume[p] += way * Volume(t); asFirst[p] += way * Normal(t).Length;
        }
        Solid = Array.ConvertAll(volume, v => v != 0); foreach (var f in open) Solid[PartOf[f]] = false;
        BodyOf = Bodies(parts, volume, [.. volume.Zip(asFirst, (v, a) => v > 0 == a > 0)]);
        for (var p = 0; p < parts.Count; p++) if (Solid[p] && volume[p] < 0 ^ BodyOf[p] != p) foreach (var f in parts[p]) flipped[f] ^= true;
        Turn(flipped);
        return flipped;
    }

    private void Turn(bool[] flipped)
    {
        for (var t = 0; t < FaceOf.Length; t++)
        {
            if (!flipped[FaceOf[t]]) continue;
            // Corners a b c become a c b: the sides ab, bc, ca become ac, cb, ba.
            (Corners[3 * t + 1], Corners[3 * t + 2]) = (Corners[3 * t + 2], Corners[3 * t + 1]);
            (Twins[3 * t], Twins[3 * t + 2]) = (Twins[3 * t + 2], Twins[3 * t]);
        }
        for (var h = 0; h < Twins.Length; h++) Twins[h] = Turned(Twins[h], flipped);
    }

    /// <summary>The name of a side after its triangle was turned round.</summary>
    private int Turned(int side, bool[] flipped) => side >= 0 && flipped[FaceOf[side / 3]] ? side - side % 3 + 2 - side % 3 : side;

    /// <summary>The body that each part belongs to. The smallest one around a solid part decides: if that is a body, the part is a hollow in it, in a mesh
    /// only if it looks the other way. Every other part is a body of its own.</summary>
    /// <param name="parts">The faces of each.</param>
    /// <param name="looksOut">Whether most of its faces look out, as they were given.</param>
    private int[] Bodies(List<List<int>> parts, double[] volume, bool[] looksOut)
    {
        int[] body = [.. Enumerable.Range(0, parts.Count)]; if (parts.Count == 1) return body;
        var low = new Vec[parts.Count]; var high = new Vec[parts.Count];
        Array.Fill(low, new(double.MaxValue, double.MaxValue, double.MaxValue)); Array.Fill(high, new(double.MinValue, double.MinValue, double.MinValue));
        for (var h = 0; h < Corners.Length; h++)
        {
            var p = PartOf[FaceOf[h / 3]]; var c = Corner(h); Vec a = low[p], b = high[p];
            low[p] = new(Math.Min(a.X, c.X), Math.Min(a.Y, c.Y), Math.Min(a.Z, c.Z)); high[p] = new(Math.Max(b.X, c.X), Math.Max(b.Y, c.Y), Math.Max(b.Z, c.Z));
        }
        bool IsAround(int q, int p) => low[q].X <= low[p].X && low[q].Y <= low[p].Y && low[q].Z <= low[p].Z && high[q].X >= high[p].X && high[q].Y >= high[p].Y && high[q].Z >= high[p].Z;
        double Size(int p) => Math.Abs(volume[p]);
        int[] order = [.. body.Where(p => Solid[p]).OrderBy(p => low[p].X)], around = new int[parts.Count]; var beside = new List<int>(); var next = 0;
        foreach (var p in order)
        {
            // From left to right, so that only those at the same place are looked at.
            while (next < order.Length && low[order[next]].X <= low[p].X) beside.Add(order[next++]);
            beside.RemoveAll(q => high[q].X < low[p].X);
            around[p] = beside.Where(q => Size(q) > Size(p) && IsAround(q, p)).OrderBy(Size).FirstOrDefault(q => IsInside(p, q), -1);
        }
        foreach (var p in order.OrderByDescending(Size)) if (around[p] is >= 0 and var q && body[q] == q && (!IsMesh || looksOut[p] != looksOut[q])) body[p] = q;
        return body;

        // Asked at places that are spread over its triangles. Of a part that only touches or crosses the other, like a bar in a frame, some are outside.
        // From inside one crosses the other an odd number of times on the way up.
        bool IsInside(int p, int q)
        {
            Vec from = low[p], to = high[p]; var above = new List<int>();
            foreach (var g in parts[q])
                for (var t = Faces[g].First; t < Faces[g].First + Faces[g].Count; t++)
                {
                    Vec a = Corner(3 * t), b = Corner(3 * t + 1), c = Corner(3 * t + 2);
                    if (!(a.X < from.X && b.X < from.X && c.X < from.X || a.X > to.X && b.X > to.X && c.X > to.X || a.Y < from.Y && b.Y < from.Y && c.Y < from.Y || a.Y > to.Y && b.Y > to.Y && c.Y > to.Y || a.Z < from.Z && b.Z < from.Z && c.Z < from.Z)) above.Add(t);
                }
            int[] own = [.. parts[p].SelectMany(f => Enumerable.Range(Faces[f].First, Faces[f].Count))]; const int places = 64;
            for (var i = 0; i < places; i++)
            {
                double u = (.3 + .7548776662466927 * i) % 1, v = (.1 + .5698402909980532 * i) % 1; if (u + v > 1) (u, v) = (1 - u, 1 - v); // evenly, however many there are
                var c = 3 * own[(long)i * own.Length / places]; var at = Corner(c) * (1 - u - v) + Corner(c + 1) * u + Corner(c + 2) * v; var inside = false;
                at = new(Math.Clamp(at.X, from.X, to.X), Math.Clamp(at.Y, from.Y, to.Y), Math.Clamp(at.Z, from.Z, to.Z)); // rounding may put it beside them
                foreach (var t in above) inside ^= IsAbove(t, at);
                if (!inside) return false;
            }
            return true;
        }
    }

    /// <summary>Whether a place is under a triangle. Of those that meet at a side or a corner only one is over it: all are measured from the place itself,
    /// which is exact where they are near, and a place on a side counts as a hair further along x, and less than that along y.</summary>
    private bool IsAbove(int t, Vec at)
    {
        Vec a = Corner(3 * t) - at, b = Corner(3 * t + 1) - at, c = Corner(3 * t + 2) - at; double u = Side(a, b), v = Side(b, c), w = Side(c, a); var left = IsLeft(u, a, b);
        return IsLeft(v, b, c) == left && IsLeft(w, c, a) == left && (v * a.Z + w * b.Z + u * c.Z) / (u + v + w) > 0;

        static double Side(Vec from, Vec to) => from.X * to.Y - from.Y * to.X;
        static bool IsLeft(double side, Vec from, Vec to) => side > 0 || side == 0 && (to.Y < from.Y || to.Y == from.Y && from.X < to.X);
    }

    private Vec Corner(int side) { var i = 3 * Corners[side]; return new(Points[i], Points[i + 1], Points[i + 2]); }
    private double Volume(int t) { var o = new Vec(Points[0], Points[1], Points[2]); return Vec.Dot(Corner(3 * t) - o, Vec.Cross(Corner(3 * t + 1) - o, Corner(3 * t + 2) - o)); }
    /// <summary>Twice as long as the triangle is large.</summary>
    private Vec Normal(int t) => Vec.Cross(Corner(3 * t + 1) - Corner(3 * t), Corner(3 * t + 2) - Corner(3 * t));
    private Vec Facet(int t) { var n = Normal(t); var l = n.Length; return l > 0 ? n * (1 / l) : default; }

    private int[] Along(int[] chain, SideTable table, bool[] flipped)
    {
        var along = new int[chain.Length - 1];
        for (var i = 0; i < along.Length; i++) along[i] = Turned(table.Find(chain[i], chain[i + 1]), flipped);
        return along;
    }

    /// <param name="uses">How many faces end here.</param>
    /// <param name="seam">Both are the same.</param>
    /// <param name="one">For the faces on one side, and <paramref name="other"/> for those on the other.</param>
    private EdgeKind Kind(int[] chain, int[] along, int uses, bool seam, double angle, SurfaceEvaluator one, SurfaceEvaluator other)
    {
        if (uses != 2) return EdgeKind.Sharp;
        var least = Math.Cos(angle); var known = seam;
        for (var i = 0; i < along.Length; i++)
        {
            var h = along[i]; if (h < 0 || Twins[h] < 0) continue; // a sliver of a face was left out here
            known = true;
            for (var end = 0; end < 2; end++)
                if (Direction(h, chain[i + end], one) is var a && Direction(Twins[h], chain[i + end], other) is var b && a != default && b != default && Vec.Dot(a, b) < least) return EdgeKind.Sharp;
        }
        return seam ? EdgeKind.Seam : known ? EdgeKind.Smooth : EdgeKind.Sharp;
    }

    /// <summary>The direction of the surface on one side of an edge, at one of its corners. None at a pole: it may be a tip, which has many.</summary>
    private Vec Direction(int side, int corner, SurfaceEvaluator at)
    {
        var t = side / 3; var face = Faces[FaceOf[t]]; if (face is not { Data.Surface: { } surface, Mesh: { } mesh }) return Facet(t);
        var i = 2 * mesh.Triangles[3 * (t - face.First) + (Corners[3 * t] == corner ? 0 : Corners[3 * t + 1] == corner ? 1 : 2)]; at.Bind(surface); at.At(mesh.Parameters[i], mesh.Parameters[i + 1], 1);
        Vec n = Vec.Cross(at.Du, at.Dv); double l = n.Length, u = at.Du.Length, v = at.Dv.Length, noise = 1e-12 * at.P.Length;
        return l > 1e-9 * u * v && u * (at.U1 - at.U0) > noise && v * (at.V1 - at.V0) > noise ? n * ((face.Turned ? -1 : 1) / l) : default;
    }

    /// <summary>Sides by their two corners, in either order.</summary>
    private sealed class SideTable
    {
        private readonly long[] _keys; private readonly int[] _values; private readonly int _mask;
        internal SideTable(int sides)
        {
            var size = 16; while (size < sides * 4L / 3) size *= 2;
            _mask = size - 1; _keys = new long[size]; _values = new int[size]; Array.Fill(_values, -1);
        }
        private int Slot(int a, int b, out long key)
        {
            key = a < b ? (long)a << 32 | (uint)b : (long)b << 32 | (uint)a; var i = (int)((ulong)key * 0x9E3779B97F4A7C15UL >> 33) & _mask;
            while (_values[i] >= 0 && _keys[i] != key) i = i + 1 & _mask;
            return i;
        }
        internal ref int At(int a, int b) { var i = Slot(a, b, out var key); _keys[i] = key; return ref _values[i]; }
        internal int Find(int a, int b) => _values[Slot(a, b, out _)];
    }
}
