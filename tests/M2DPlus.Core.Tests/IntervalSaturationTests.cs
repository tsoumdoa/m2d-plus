using M2DPlus.Core.Experimental.IntervalVisibility;
using Xunit;
using static M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer;

namespace M2DPlus.Core.Tests;

/// <summary>A line that many small triangles hide together gets the plain union of what each hides, in any order. Guards every shortcut.</summary>
public sealed class IntervalSaturationTests
{
    private const double Tolerance = .01;
    private static Triangle[] Strip(double x0, double x1, double z = 5) =>
        [new(new(x0, -1, z), new(x1, -1, z), new(x1, 1, z), 0), new(new(x0, -1, z), new(x1, 1, z), new(x0, 1, z), 0)];

    [Fact] public void StripsHideALineInWhateverOrderTheyCome()
    {
        IntervalLine line = new([0, 0, 0, 10, 0, 0]);
        foreach (var order in Orders([0, 1, 2, 3, 4]))
        {
            IntervalPiece[] Solve(params int[] skip) => IntervalEngine.Solve([.. order.Except(skip).SelectMany(i => Strip(2 * i, 2 * i + 2))], [line], Tolerance, 1).Pieces;
            Assert.Equal([new(0, 0, 1, false)], Solve());
            var gap = Solve(2); Assert.Equal([false, true, false], gap.Select(p => p.Visible));
            Assert.Equal(.4, gap[1].From, 5); Assert.Equal(.6, gap[1].To, 5);
        }
    }

    [Theory] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)]
    public void TheWholeSceneEqualsTheUnionOfEachTriangleAlone(int seed)
    {
        var random = new Random(seed); double F(double lo, double hi) => lo + random.NextDouble() * (hi - lo);
        Triangle[] triangles = [.. Enumerable.Range(0, 150).Select(i =>
        {
            double x = F(0, 20), y = F(0, 20), z = F(0, 10); Vertex V() => new(x + F(-4, 4), y + F(-4, 4), z + F(-1, 1)); return new Triangle(V(), V(), V(), i % 40);
        })];
        IntervalLine[] lines = [.. Enumerable.Range(0, 60).Select(i => new IntervalLine([F(0, 20), F(0, 20), F(0, 10), F(0, 20), F(0, 20), F(0, 10)], i % 3 == 0 ? -1 : i % 40, -1, i % 2 == 0 ? .3 : 0))];
        var whole = IntervalEngine.Solve(triangles, lines, Tolerance, 4).Pieces.ToLookup(p => p.Line);
        var alone = triangles.SelectMany(t => IntervalEngine.Solve([t], lines, Tolerance, 1).Pieces).Where(p => !p.Visible).ToLookup(p => p.Line);
        int hidden = 0, visible = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            // Between every two ends that occur anywhere; slivers below the engine's rounding gap decide nothing.
            double[] ends = [.. whole[i].Concat(alone[i]).SelectMany(p => new[] { p.From, p.To }).Append(0).Append(1).Distinct().Order()];
            for (var k = 1; k < ends.Length; k++)
            {
                if (ends[k] - ends[k - 1] < 1e-3) continue;
                var at = (ends[k] + ends[k - 1]) / 2; var want = !alone[i].Any(p => p.From < at && at < p.To);
                Assert.Equal(want, whole[i].First(p => at <= p.To).Visible); if (want) visible++; else hidden++;
            }
        }
        Assert.True(hidden > 100 && visible > 20, $"{hidden} hidden and {visible} visible stretches");
    }

    private static IEnumerable<int[]> Orders(int[] items) => items.Length < 2 ? [items] : items.SelectMany(i => Orders([.. items.Where(j => j != i)]).Select(rest => (int[])[i, .. rest]));
}
