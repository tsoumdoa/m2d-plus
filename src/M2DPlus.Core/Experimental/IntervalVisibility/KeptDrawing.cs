using M2DPlus.Core.Experimental.SurfaceMeshing;
using Triangle = M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer.Triangle;

namespace M2DPlus.Core.Experimental.IntervalVisibility;

/// <summary>An object of the model.</summary>
/// <param name="Place">From the object into the model. It moves, turns, mirrors or scales evenly.</param>
/// <param name="Clear">Glass. It is drawn, and hides nothing, not even itself.</param>
/// <param name="Whole">The plane does not cut it, and the view does not end behind it.</param>
public readonly record struct PlacedShape(ObjectShape Shape, Affine Place, bool Clear = false, bool Whole = false);

/// <summary>
/// A drawing that can be kept: each line remembers which parts of it are seen. Whether a triangle hides a line depends on those two alone, and
/// whether a line is drawn twice only on the lines at that place. So when objects change, the lines at their old and new places are looked at
/// again, all in one go, and the result is the same as from scratch.
///
/// A drawing never changes. A new one shares what stayed the same with the one before.
/// </summary>
public sealed class KeptDrawing
{
    /// <param name="InView">Null when the object does not reach into the view.</param>
    public sealed record Item(PlacedShape Placed, ShapeInView? InView)
    {
        public ObjectShape Shape => Placed.Shape;
        public Affine Place => Placed.Place;
        /// <summary>For each stroke what is drawn of it, in order. The rest is hidden, or lies on another line.</summary>
        public Stretch[][] Drawn { get; internal init; } = [];
    }

    public DrawnView View { get; }
    public IReadOnlyList<Item> Objects => _objects;
    /// <summary>What the last look had to deal with.</summary>
    public int Changed { get; private init; }
    public int Triangles { get; private init; }
    public int Lines { get; private init; }
    public long Bytes { get; }
    /// <summary>Sees what the engine is given. Only the bench sets it.</summary>
    public static Action<Triangle[], IReadOnlyList<IntervalLine>, double>? Given { get; set; }

    private readonly Item[] _objects;

    /// <summary>More places than this are looked at as one: everything.</summary>
    private const int MostPlaces = 64;

    private KeptDrawing(DrawnView view, Item[] objects)
    { View = view; _objects = objects; Bytes = objects.Sum(o => 120 + (o.InView?.Bytes ?? 0) + o.Drawn.Sum(d => 48L + 24L * d.Length)); }

    /// <param name="objects">In their order, which decides between lines that are alike in everything else.</param>
    /// <param name="before">An earlier drawing. It saves work when it shows the same view.</param>
    /// <param name="budget">Working memory. Exceeding it throws <see cref="MemoryRefusal"/>.</param>
    public static KeptDrawing Draw(IReadOnlyList<PlacedShape> objects, DrawnView view, KeptDrawing? before, int threads, long budget = long.MaxValue, CancellationToken token = default)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = token }; token.ThrowIfCancellationRequested();
        var now = new Item[objects.Count]; var fresh = new List<int>(); var gone = new List<Item>();
        if (before is not null && before.View != view) before = null;
        if (before is null) for (var i = 0; i < now.Length; i++) fresh.Add(i);
        else Match(before._objects, objects, now, fresh, gone);
        new Crew<ShapeInView.Tools>(() => new(view, token), options).Run(fresh.Count, (tools, i) => now[fresh[i]] = new(objects[fresh[i]], ShapeInView.Of(objects[fresh[i]], view, tools)));

        List<Extent>? places = null;
        if (before is not null && fresh.Count + gone.Count <= 8 * MostPlaces)
        {
            var margin = 2 * (view.Tolerance + view.Mesh + Look.Beside(view));
            places = Merged([.. gone.Concat(fresh.Select(i => now[i])).Where(o => o.InView is not null).Select(o => o.InView!.Extent.Grown(margin))]);
            if (places.Count == 0) return new(view, now) { Changed = fresh.Count + gone.Count };
            if (places.Count > MostPlaces) places = null;
        }
        return new Look(now, view, places, fresh, budget, options).Run(fresh.Count + gone.Count);
    }

    /// <summary>Finds the objects that are as they were, and in the same order.</summary>
    private static void Match(Item[] before, IReadOnlyList<PlacedShape> objects, Item[] now, List<int> fresh, List<Item> gone)
    {
        var known = new Dictionary<PlacedShape, Queue<int>>(); var kept = new bool[before.Length]; var last = -1;
        for (var i = 0; i < before.Length; i++)
        {
            if (!known.TryGetValue(before[i].Placed, out var at)) known.Add(before[i].Placed, at = new());
            at.Enqueue(i);
        }
        for (var i = 0; i < now.Length; i++)
        {
            if (known.TryGetValue(objects[i], out var at)) while (at.TryPeek(out var k) && k <= last) at.Dequeue();
            if (at is not { Count: > 0 }) { fresh.Add(i); continue; }
            last = at.Dequeue(); kept[last] = true; now[i] = before[last];
        }
        for (var i = 0; i < before.Length; i++) if (!kept[i]) gone.Add(before[i]);
    }

    private static List<Extent> Merged(List<Extent> boxes)
    {
        for (var again = true; again;)
        {
            again = false;
            for (var i = 0; i < boxes.Count; i++)
                for (var k = boxes.Count - 1; k > i; k--)
                    if (boxes[i].Meets(boxes[k])) { boxes[i] = boxes[i].With(boxes[k]); boxes.RemoveAt(k); again = true; }
        }
        return boxes;
    }

    /// <summary>Works out what is seen at some places, or everywhere.</summary>
    private sealed class Look
    {
        /// <param name="Stretches">The parts of the stroke that are looked at.</param>
        private sealed record Asked(int Stroke, (double From, double To)[] Stretches) { internal int First; internal SingleLines.Line Line = null!; }
        private sealed class Part { internal Triangle[] Triangles = []; internal List<Asked> Asked = []; internal int FirstTriangle, FirstFace; internal Extent[]? Places; }

        private static readonly (double From, double To)[] Whole = [(0, 1)];
        private readonly Item[] _objects; private readonly DrawnView _view; private readonly Extent[]? _places; private readonly bool[] _fresh;
        private readonly ParallelOptions _options; private readonly long _budget; private readonly Part?[] _parts;
        /// <summary>A line can lose its place to another one this far away. So a place is written this much smaller than it is looked at.</summary>
        internal static double Beside(DrawnView view) => view.Tolerance + 2 * view.Mesh;

        /// <param name="places">None meets another, so no part of a line is looked at twice.</param>
        internal Look(Item[] objects, DrawnView view, List<Extent>? places, List<int> fresh, long budget, ParallelOptions options)
        {
            _objects = objects; _view = view; _places = places?.ToArray(); _budget = budget; _options = options; _parts = new Part?[objects.Length]; _fresh = new bool[objects.Length];
            foreach (var i in fresh) _fresh[i] = true;
        }

        internal KeptDrawing Run(int changed)
        {
            Parallel.For(0, _objects.Length, _options, i => _parts[i] = Collect(i));
            int triangles = 0, faces = 0; var lines = new List<IntervalLine>(); var all = new List<SingleLines.Line>();
            for (var i = 0; i < _parts.Length; i++)
            {
                if (_parts[i] is not { } part) continue;
                var face = part.FirstFace = faces; part.FirstTriangle = triangles; triangles += part.Triangles.Length; faces += _objects[i].Shape.Faces.Length + 1;
                foreach (var asked in part.Asked)
                {
                    var stroke = _objects[i].InView!.Strokes[asked.Stroke]; asked.First = lines.Count; var shape = _objects[i].Shape;
                    var round = stroke.Curve is not null || stroke.Role == StrokeRole.End && shape.Faces[stroke.FaceA].Round;
                    all.Add(asked.Line = new(stroke, round, (long)i << 32 | (uint)asked.Stroke));
                    if (stroke.Role == StrokeRole.Behind) { asked.Line.Stretches = [.. asked.Stretches.Select(s => new Stretch(s.From, s.To, false))]; continue; }
                    // An outline along an edge where the faces run into each other is like one within a face.
                    var turns = stroke.Role == StrokeRole.Fold || stroke is { Role: StrokeRole.Outline, Edge: >= 0 } && shape.Edges[stroke.Edge].Kind != EdgeKind.Sharp;
                    var error = stroke.Role switch { _ when turns => _view.Mesh * 1.1 + _view.Tolerance, StrokeRole.Wire => _view.FreeCurve, StrokeRole.Point => 0, _ when shape.IsMesh => 0, StrokeRole.End => _view.Mesh, _ when stroke.Edge < 0 => 0, _ => _view.Mesh * 1.1 + shape.Edges[stroke.Edge].Off };
                    foreach (var (from, to) in asked.Stretches)
                        lines.Add(new(stroke.Part(from, to), stroke.FaceA < 0 ? -1 : face + stroke.FaceA, stroke.FaceB < 0 ? -1 : face + stroke.FaceB, error, turns));
                }
            }
            var own = 80L * triangles; if (own > _budget) throw new MemoryRefusal("memory admission: the triangles in this view exceed the budget");
            var table = new Triangle[triangles];
            Parallel.For(0, _parts.Length, _options, i =>
            {
                if (_parts[i] is not { } part) return;
                for (var t = 0; t < part.Triangles.Length; t++) table[part.FirstTriangle + t] = part.Triangles[t] with { Face = part.FirstFace + part.Triangles[t].Face };
            });
            Given?.Invoke(table, lines, _view.Tolerance);
            var pieces = IntervalEngine.Solve(table, lines, _view.Tolerance, _options.MaxDegreeOfParallelism, _budget - own, _options.CancellationToken).Pieces;
            var first = new int[lines.Count + 1]; foreach (var piece in pieces) first[piece.Line + 1]++; for (var i = 0; i < lines.Count; i++) first[i + 1] += first[i];
            Parallel.ForEach(_parts, _options, part =>
            {
                foreach (var asked in part?.Asked ?? [])
                {
                    if (asked.Line.Stroke.Role == StrokeRole.Behind) continue;
                    var found = new List<Stretch>();
                    for (var s = 0; s < asked.Stretches.Length; s++)
                    {
                        var (from, to) = asked.Stretches[s];
                        for (var k = first[asked.First + s]; k < first[asked.First + s + 1]; k++)
                            if (pieces[k].Visible || _view.Hidden && asked.Line.Stroke.Role != StrokeRole.End) found.Add(new(from + pieces[k].From * (to - from), from + pieces[k].To * (to - from), pieces[k].Visible));
                    }
                    asked.Line.Stretches = [.. found];
                }
            });
            SingleLines.Remove([.. all], Cuts(), _view.Mesh, _options);

            var objects = (Item[])_objects.Clone();
            Parallel.For(0, _parts.Length, _options, i => { if (_parts[i] is { } part && part.Asked.Count > 0) objects[i] = objects[i] with { Drawn = Write(i, part) }; });
            return new(_view, objects) { Changed = changed, Triangles = triangles, Lines = lines.Count };
        }

        /// <summary>The triangles and lines of an object that take part, or null when it is somewhere else.</summary>
        private Part? Collect(int i)
        {
            if (_objects[i].InView is not { } seen) return null;
            if (_places is null || _fresh[i]) return new() { Triangles = seen.Triangles, Asked = [.. seen.Strokes.Select((_, s) => new Asked(s, Whole))] };
            var places = Array.FindAll(_places, p => p.Meets(seen.Extent)); if (places.Length == 0) return null;
            var part = new Part { Places = places, Triangles = Array.FindAll(seen.Triangles, t => Meets(Around(t), places)) }; var found = new List<(double From, double To)>();
            for (var s = 0; s < seen.Strokes.Length; s++)
            {
                found.Clear(); foreach (var place in places) seen.Strokes[s].Within(place, found);
                if (found.Count > 0) part.Asked.Add(new(s, [.. found.Order()]));
            }
            return part;
        }
        private static bool Meets(in Extent box, Extent[] places) { foreach (var p in places) if (p.Meets(box)) return true; return false; }
        private static Extent Around(in Triangle t) => new(Math.Min(t.A.X, Math.Min(t.B.X, t.C.X)), Math.Min(t.A.Y, Math.Min(t.B.Y, t.C.Y)), Math.Max(t.A.X, Math.Max(t.B.X, t.C.X)), Math.Max(t.A.Y, Math.Max(t.B.Y, t.C.Y)));

        private List<(double, double, double, double, double)> Cuts()
        {
            var cuts = new List<(double, double, double, double, double)>();
            for (var i = 0; i < _parts.Length; i++)
            {
                if (_parts[i] is not { } part) continue;
                foreach (var loop in _objects[i].InView!.Regions.SelectMany(r => r.Loops))
                {
                    var n = loop.Points.Length / 2; (double X, double Y)? At(int k) => loop.Closed || k >= 0 && k < n ? (loop.Points[2 * ((k + n) % n)], loop.Points[2 * ((k + n) % n) + 1]) : null;
                    for (var k = 0; k < loop.Faces.Length; k++)
                    {
                        if (loop.Faces[k] < 0) continue; // the border of the crop is no line
                        var (x0, y0) = At(k)!.Value; var (x1, y1) = At(k + 1)!.Value;
                        if (part.Places is not null && !Meets(new(Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1)), part.Places)) continue;
                        var round = _objects[i].Shape.Faces[loop.Faces[k]].Round;
                        cuts.Add((x0, y0, x1, y1, round ? SingleLines.Bend(At(k - 1), (x0, y0), (x1, y1), At(k + 2), _view.Mesh) : 0));
                    }
                }
            }
            return cuts;
        }

        /// <summary>What was drawn before away from the places, and what is found now in them.</summary>
        private Stretch[][] Write(int i, Part part)
        {
            var drawn = part.Places is null ? new Stretch[_objects[i].InView!.Strokes.Length][] : (Stretch[][])_objects[i].Drawn.Clone(); var inside = new List<(double From, double To)>();
            foreach (var asked in part.Asked)
            {
                var now = asked.Line.Stretches;
                if (part.Places is not null)
                {
                    inside.Clear(); foreach (var place in part.Places) asked.Line.Stroke.Within(place.Grown(-Beside(_view)), inside);
                    if (inside.Count == 0) continue;
                    inside.Sort(); var outside = new List<(double From, double To)>(); double at = 0;
                    foreach (var (from, to) in inside) { if (from > at) outside.Add((at, from)); at = Math.Max(at, to); }
                    if (at < 1) outside.Add((at, 1));
                    now = [.. Only(now, inside), .. Only(drawn[asked.Stroke], outside)];
                }
                drawn[asked.Stroke] = Joined(now);
            }
            return drawn;
        }

        private static IEnumerable<Stretch> Only(Stretch[] stretches, List<(double From, double To)> where)
        {
            foreach (var s in stretches)
                foreach (var (from, to) in where)
                    if (Math.Min(s.To, to) > Math.Max(s.From, from)) yield return s with { From = Math.Max(s.From, from), To = Math.Min(s.To, to) };
        }

        /// <summary>In order, and as few as possible. Anything shorter than rounding goes.</summary>
        private static Stretch[] Joined(Stretch[] stretches)
        {
            Array.Sort(stretches, (a, b) => a.From.CompareTo(b.From)); var n = 0; const double Rounding = 1e-9;
            foreach (var s in stretches)
            {
                if (n > 0 && stretches[n - 1].Visible == s.Visible && s.From <= stretches[n - 1].To + Rounding) stretches[n - 1] = stretches[n - 1] with { To = Math.Max(stretches[n - 1].To, s.To) };
                else if (s.To - s.From > Rounding) stretches[n++] = s;
            }
            return n == stretches.Length ? stretches : stretches[..n];
        }
    }
}
