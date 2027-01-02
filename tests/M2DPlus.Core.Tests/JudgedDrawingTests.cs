using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Measurements;
using Xunit;

namespace M2DPlus.Core.Tests;

public sealed partial class KeptDrawingTests
{
    /// <summary>As real drawings have them, and finer for the judge.</summary>
    private static readonly Lazy<(ObjectShape[] Drawn, ObjectShape[] Judged)> Fine = new(() => (All(.1), All(.05)));
    private static ObjectShape[] All(double mesh) => [.. Bodies.Select(b => Shape(b, mesh)), .. Meshes];

    [Theory, MemberData(nameof(Seeds))]
    public void WhatIsDrawnIsWhatIsSeen(int seed)
    {
        var random = new Random(seed); var scene = Enumerable.Range(0, 40).Select(_ => Random(random)).ToArray(); double left = 0;
        foreach (var n in new[] { seed, seed + 2 })
        {
            // Where the plane is as high as the middle of a ball that it leaves alone, the ball would turn away exactly at the lid of something else.
            PlacedShape[] As(ObjectShape[] shapes) => [.. scene.Select(s => s with { Shape = shapes[Array.IndexOf(Kinds, s.Shape)], Whole = s.Whole && n % Views.Length != 6 })];
            var view = Views[n % Views.Length] with { Mesh = .1, FreeCurve = .25, Hidden = true, Tangents = false, Seams = false, FarLines = true }; var drawing = KeptDrawing.Draw(As(Fine.Value.Drawn), view, null, 4); var lines = Lines(drawing);
            // A few things meet exactly where one of them turns away. There it is a matter of rounding. Where a line touches a round one both are drawn,
            // and so are the sides of a coarse mesh that lie almost on each other when it is seen from its edge.
            var verdict = new DrawingJudge(As(Fine.Value.Judged), view, .5).Judge(lines, 40, 1);
            Assert.True(verdict.Needed > 10_000 && verdict.Missing <= .002 * verdict.Needed && verdict.Wrong <= .0002 * verdict.Visible && verdict.Covered + verdict.Bare < 10 && verdict.Doubled < .01 * verdict.Visible, $"view {n % Views.Length}: {verdict}");
            var (ends, bare) = verdict.Changes.GetValueOrDefault(DrawingJudge.Change.Back); Assert.True(bare <= .002 * ends, $"view {n % Views.Length}: no line at {bare:F0} of {ends:F0} of the far end");

            // What is left out lies on another line.
            var near = new DrawingJudge.Near(lines, 20);
            foreach (var item in drawing.Objects)
                for (var s = 0; s < item.Drawn.Length; s++)
                {
                    var stroke = item.InView!.Strokes[s]; double at = 0; if (stroke.Role == StrokeRole.End) continue; // drawn only where it is seen
                    foreach (var (from, to) in item.Drawn[s].Select(d => (d.From, d.To)).Append((1, 1)))
                    {
                        for (var t = at + .5 / stroke.Length; t < from; t += 7 / stroke.Length) { var p = stroke.Part(t, 1, out _); left++; Assert.True(near.Has(p[0], p[1], .5), $"view {n % Views.Length}: {stroke.Role} at {p[0]:F1}, {p[1]:F1} is not drawn"); }
                        at = to;
                    }
                }
        }
        Assert.True(left > 0);
    }

    private static List<DrawingJudge.Line> Lines(KeptDrawing drawing)
    {
        var lines = new List<DrawingJudge.Line>();
        for (var i = 0; i < drawing.Objects.Count; i++)
        {
            var item = drawing.Objects[i]; if (item.InView is not { } seen) continue;
            foreach (var l in seen.Regions.SelectMany(r => r.Loops))
            {
                var p = new List<double>(); for (var k = 0; k < l.Points.Length; k += 2) p.AddRange([l.Points[k], l.Points[k + 1], drawing.View.Cut]);
                if (l.Closed) p.AddRange(p[..3]);
                lines.Add(new([.. p], DrawingJudge.Kind.Cut, i));
            }
            for (var s = 0; s < seen.Strokes.Length; s++)
                foreach (var d in item.Drawn[s]) lines.Add(new(seen.Strokes[s].Part(d.From, d.To, out _), d.Visible ? DrawingJudge.Kind.Visible : DrawingJudge.Kind.Hidden, i, seen.Strokes[s].Role == StrokeRole.Wire || item.Placed.Clear));
        }
        return lines;
    }
}
