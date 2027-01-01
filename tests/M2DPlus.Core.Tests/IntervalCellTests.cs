using M2DPlus.Core.Experimental.IntervalVisibility;
using Xunit;
using static M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer;

namespace M2DPlus.Core.Tests;

public sealed class IntervalCellTests
{
    [Fact]
    public void LocalEditsAndReplacementsMatchFreshClassification()
    {
        var cache = new IntervalEngine.CellCache();
        var triangles = new List<Triangle>();
        var lines = new List<IntervalLine>();
        for (var y = 0; y < 50; y++)
        for (var x = 0; x < 50; x++)
        {
            triangles.Add(new(new(x, y, 1), new(x + .9, y, 1), new(x, y + .9, 1), triangles.Count));
            lines.Add(new([x, y + .2, 0, x + .95, y + .2, 0]));
        }
        void Check(double tolerance = .01)
        {
            var fresh = IntervalEngine.Solve([.. triangles], lines, tolerance, 1);
            var replay = IntervalEngine.Solve([.. triangles], lines, tolerance, 4, cache: cache);
            Assert.Equal(fresh.Pieces, replay.Pieces);
        }
        Check(); Assert.Equal(0, cache.Hits);
        Check(); Assert.True(cache.Hits > 1);
        var previous = cache.Hits;
        triangles[1200] = triangles[1200] with { A = new(10, 12, -1) };
        Check(); Assert.InRange(cache.Hits, 1, previous - 1);
        triangles.RemoveAt(33); Check();
        lines[50] = new([0, 1, 0]); Check();
        lines[81] = lines[81] with { FaceA = 81, OwnError = 2 }; Check();
        Check(.02); Assert.Equal(0, cache.Hits);
        Assert.Throws<OperationCanceledException>(() => IntervalEngine.Solve([.. triangles], lines, .02, 1,
            token: new CancellationToken(true), cache: cache));
        Check(.02); Assert.True(cache.Hits > 0);
        IntervalEngine.Solve([], [], .02, 1, cache: cache);
        Assert.Equal(0, cache.Hits);
        Check(.02); Assert.Equal(0, cache.Hits);
    }
}
