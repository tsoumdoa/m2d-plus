using System.Text.Json;
using M2DPlus.Core.Experimental.RasterVisibility;
using Xunit;
using static M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer;

namespace M2DPlus.Core.Tests;

public sealed class RasterVisibilityTests
{
    private static EffectiveSettings Resolve(params string[] lines) => Settings.Resolve(
        [new("v", "Top", ViewSourceKind.Direction, false, 100, .001)], [lines], DocumentUnits.Millimetres).Views[0];
    [Fact] public void RasterIsOptInAndKeysItsPrecisionPolicyThroughSettingsAndTransport()
    {
        var hld = Resolve(); var raster = Resolve("visibility=RASTER");
        Assert.Equal(VisibilityMode.Raster, raster.Visibility);
        Assert.Equal(hld.VisibilityKey(), Resolve("visibility=hld").VisibilityKey());
        Assert.DoesNotContain("raster", hld.VisibilityKey());
        Assert.Contains(RasterPolicy.Identity, raster.VisibilityKey());
        Assert.Contains(RasterPolicy.Identity, Settings.RunText(["visibility=raster"]));
        Assert.Contains(RasterPolicy.Identity, Settings.RunText(new SettingsRow([KeyValuePair.Create("visibility", "raster")])));
        var options = new JsonSerializerOptions(); options.Converters.Add(new WorkerSettingsConverter());
        var restored = JsonSerializer.Deserialize<EffectiveSettings>(JsonSerializer.Serialize(raster, options), options)!;
        Assert.Equal(raster.VisibilityKey(), restored.VisibilityKey());
    }
    [Theory] [InlineData(1)] [InlineData(4)]
    public void RaysUseTriangleCoverageAndDepthWithNoSlopeOrFaceIdShortcut(int threads)
    {
        Triangle[] triangles = [new(new(0,0,10), new(2,0,2), new(0,2,10), 7)];
        var grid = new RasterBuffer(0,0,2,2,1,triangles,threads, orderTriangles: true, allowPixelHints: false);
        Assert.False(grid.Visible(new(.5,.5,7), .01)); // Actual surface is z=8.
        Assert.True(grid.Visible(new(.5,.5,9), .01));
        Assert.True(grid.Visible(new(1.9,1.9,0), .01)); // Plane extrapolation would wrongly hide it.
        Assert.False(grid.Visible(new(.5,.5,7.98), .01)); // No pixel/slope allowance.
        Assert.True(grid.Visible(new(.5,.5,7.995), .01)); // Declared tessellation allowance.
    }
    [Fact] public void SubpixelOccludersNeedNotCoverAPixelCentre()
    {
        Triangle[] triangles = [new(new(.1,.1,2),new(.2,.1,2),new(.1,.2,2),3)];
        var grid = new RasterBuffer(0,0,1,1,1,triangles,1, orderTriangles: true, allowPixelHints: false);
        Assert.False(grid.Visible(new(.125,.125,1), .001));
        Assert.True(grid.Visible(new(.3,.3,1), .001));
    }
    [Fact] public void FoldedFaceCannotExposeItsOwnRearCandidateAndWindingIsIrrelevant()
    {
        Triangle[] triangles = [new(new(0,0,2),new(1,1,2),new(1,0,2),7), new(new(0,0,2),new(0,1,2),new(1,1,2),7)];
        foreach (var threads in new[] {1,4})
        {
            var grid = new RasterBuffer(0,0,1,1,64,triangles,threads, orderTriangles: true, allowPixelHints: false);
            Assert.False(grid.Visible(new(.5,.5,1), .01));
            Assert.True(grid.Visible(new(.5,.5,3), .01));
            Assert.True(grid.Visible(new(-1,.5,1), .01));
        }
    }
    [Fact] public void MemoryAdmissionIncludesTrianglesAndClampsImageAndCancellationIsObserved()
    {
        Assert.True(RasterPolicy.Reservation(new(1000,1000,1000,100)) > RasterPolicy.Reservation(new(1000,1,1,1)));
        Triangle[] triangles = [new(new(0,0,2),new(1,0,2),new(0,1,2),1)];
        Assert.Throws<NotSupportedException>(()=>new RasterBuffer(0,0,1,1,8192,triangles,1, orderTriangles: true, allowPixelHints: false, budgetBytes: 1024));
        var grid = new RasterBuffer(0,0,1,1,8192,triangles,1, orderTriangles: true, allowPixelHints: false, budgetBytes: 128*RasterPolicy.MiB);
        Assert.True(grid.Width < 8192); Assert.True(grid.EstimatedBytes <= 128*RasterPolicy.MiB);
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(()=>new RasterBuffer(0,0,1,1,64,triangles,1, orderTriangles: true, allowPixelHints: false, token:cancel.Token));
    }
    [Fact] public void LastEffectiveVisibilityControlsRunPolicyIncludingPerViewRows()
    {
        Assert.DoesNotContain(RasterPolicy.Identity, Settings.RunText(["visibility=raster", "visibility=hld"]));
        Assert.Contains(RasterPolicy.Identity, Settings.RunText(["visibility=hld", "visibility=raster"]));
        Assert.Contains(RasterPolicy.Identity, Settings.RunText(["[Top]", "visibility=raster", "[Front]", "visibility=hld"]));
        Assert.DoesNotContain(RasterPolicy.Identity, Settings.RunText(["visibility=raster", "visibility=pipes # last valid"]));
    }
    [Fact] public void ReservationWeightsCurvedFacesAndReusesExistingWorkerHeadroom()
    {
        var planar = new SceneCost(1000, 1000, 0, 100);
        var curved = planar with { CurvedBrepFaces = 500, CurvedBrepEdges = 1500 };
        Assert.Equal(2000, RasterPolicy.EstimatedTriangles(planar));
        Assert.True(RasterPolicy.ProjectionEstimate(curved) > RasterPolicy.ProjectionEstimate(planar));
        Assert.Equal(0, RasterPolicy.WorkerExtra(planar));
        var covered = new SceneCost(1000, 10_000, 0, 100) { CurvedBrepFaces = 5000, CurvedBrepEdges = 50_000 };
        Assert.Equal(0, RasterPolicy.Reservation(covered));
        Assert.Equal(0, RasterPolicy.WorkerExtra(covered));
        var coveredProjection = RasterPolicy.ProjectionReservation(covered, 1, covered.Estimate(1));
        Assert.Equal(RasterPolicy.ProjectionEstimate(covered), coveredProjection);
        Assert.Equal(0, RasterPolicy.AdditionalReservation(covered, coveredProjection));
        var budget = planar.Estimate(2) + RasterPolicy.MinimumReservation(planar) - 1;
        Assert.Equal(0, RasterPolicy.ProjectionReservation(planar, 2, budget));
        budget += 64 * RasterPolicy.MiB;
        var reservation = RasterPolicy.ProjectionReservation(planar, 2, budget);
        Assert.Equal(budget, planar.Estimate(2) + reservation);
        var grid = new RasterBuffer(0, 0, 1, 1, 8192, [], 1, orderTriangles: true, allowPixelHints: false, budgetBytes: reservation);
        Assert.True(grid.EstimatedBytes <= reservation);
    }
    [Theory] [InlineData(0)] [InlineData(1_000_000)]
    public void EdgeOnSurveySliversUseRelativeAreaWhileOrdinaryTrianglesStillOcclude(double offset)
    {
        Triangle sliver = new(new(offset,offset,10), new(offset+100_000,offset,10), new(offset+50_000,offset+1e-8,10), 1);
        Assert.True(sliver.Degenerate);
        var grid = new RasterBuffer(offset,offset,100_000,1,64,[sliver],1, orderTriangles: true, allowPixelHints: false);
        Assert.True(grid.Visible(new(offset+50_000,offset+2e-9,0), .001));
        Triangle ordinary = new(new(offset,offset,10), new(offset+100_000,offset,10), new(offset,offset+1,10), 2);
        Assert.False(ordinary.Degenerate);
        Assert.False(new RasterBuffer(offset,offset,100_000,1,64,[ordinary],1, orderTriangles: true, allowPixelHints: false).Visible(new(offset+100,offset+.1,0), .001));
    }

    [Fact] public void CurvedEstimateHasNoDownwardDensityThresholds()
    {
        long previous = 0;
        for (var faces = 0; faces <= 10_000; faces++)
        {
            var triangles = RasterPolicy.EstimatedTriangles(new(1000, faces, 0, 1) { CurvedBrepFaces = faces });
            Assert.True(triangles >= previous); previous = triangles;
        }
    }

    [Theory] [InlineData(1,true,false)] [InlineData(4,true,false)] [InlineData(1,false,false)] [InlineData(4,false,false)]
    [InlineData(1,false,true)] [InlineData(4,false,true)]
    public void DepthOrderedBinsMatchLegacyTilePredicateAtBoundariesAndRandomRays(int threads, bool ordered, bool hints)
    {
        var random = new Random(4721);
        var triangles = Enumerable.Range(0, 180).Select(i =>
        {
            Vertex Vertex() => new(random.NextDouble() * 70 - 3, random.NextDouble() * 70 - 3, random.NextDouble() * 20 - 10);
            return new Triangle(Vertex(), Vertex(), Vertex(), i % 3);
        }).Concat([
            new Triangle(new(31.99,31.99,8), new(32.01,31.99,8), new(32,32.01,8), 1),
            new Triangle(new(0,0,4), new(64,0,4), new(0,64,4), 1),
            new Triangle(new(0,0,7), new(0,64,7), new(64,0,7), 1),
            new Triangle(new(1,1,100), new(1,1,100), new(1,1,100), 1),
            new Triangle(new(1,1,double.PositiveInfinity), new(8,1,2), new(1,8,2), 1),
            new Triangle(new(1,1,double.NegativeInfinity), new(8,1,2), new(1,8,2), 1),
            new Triangle(new(double.PositiveInfinity,1,2), new(8,1,2), new(1,8,2), 1),
            new Triangle(new(double.NegativeInfinity,1,2), new(8,1,2), new(1,8,2), 1)
        ]).Concat(Enumerable.Range(0,4096).Select(i =>
            new Triangle(new(1,1,-2), new(8,1,-2), new(1,8,-2), i))).ToArray();
        var grid = new RasterBuffer(0,0,64,64,64,triangles,threads,orderTriangles:ordered,allowPixelHints:hints);
        if (hints)
        {
            var plain = new RasterBuffer(0,0,64,64,64,triangles,threads,orderTriangles:ordered,allowPixelHints:false);
            Assert.Equal(plain.Bytes+grid.Width*grid.Height*4,grid.Bytes);
            Assert.Equal(plain.EstimatedBytes+grid.Width*grid.Height*12,grid.EstimatedBytes);
        }
        var modes = new[]
        {
            new RasterBuffer(0,0,64,64,64,triangles,threads,orderTriangles:false,allowPixelHints:false),
            new RasterBuffer(0,0,64,64,64,triangles,threads,orderTriangles:true,allowPixelHints:false),
            new RasterBuffer(0,0,64,64,64,triangles,threads,orderTriangles:false,allowPixelHints:true)
        };
        void Check(Vertex point, double bias)
        {
            var expected = Legacy(point,bias);
            Assert.Equal(expected,grid.Visible(point,bias));
            foreach (var mode in modes) Assert.Equal(expected,mode.Visible(point,bias));
        }
        bool Legacy(Vertex point, double bias)
        {
            var x = (int)Math.Floor(point.X/grid.Pixel); var y = (int)Math.Floor(point.Y/grid.Pixel);
            if (x < 0 || y < 0 || x >= grid.Width || y >= grid.Height) return true;
            foreach (var t in triangles)
            {
                if (t.Degenerate) continue;
                var left = Math.Max(0,(int)Math.Floor(Math.Min(t.A.X,Math.Min(t.B.X,t.C.X))/grid.Pixel));
                var right = Math.Min(grid.Width-1,(int)Math.Floor(Math.Max(t.A.X,Math.Max(t.B.X,t.C.X))/grid.Pixel));
                var bottom = Math.Max(0,(int)Math.Floor(Math.Min(t.A.Y,Math.Min(t.B.Y,t.C.Y))/grid.Pixel));
                var top = Math.Min(grid.Height-1,(int)Math.Floor(Math.Max(t.A.Y,Math.Max(t.B.Y,t.C.Y))/grid.Pixel));
                if (left > right || bottom > top || x / 32 < left / 32 || x / 32 > right / 32 || y / 32 < bottom / 32 || y / 32 > top / 32) continue;
                if (Math.Max(t.A.Z,Math.Max(t.B.Z,t.C.Z)) <= point.Z + bias) continue;
                var u = ((t.B.X-point.X)*(t.C.Y-point.Y)-(t.B.Y-point.Y)*(t.C.X-point.X))/t.Area;
                var v = ((t.C.X-point.X)*(t.A.Y-point.Y)-(t.C.Y-point.Y)*(t.A.X-point.X))/t.Area;
                if (u >= -1e-10 && v >= -1e-10 && u+v <= 1+1e-10 && t.Depth(point.X,point.Y) > point.Z+bias) return false;
            }
            return true;
        }
        foreach (var x in new[] {-1d,0,1e-12,31.999999999,32,32.000000001,63.999999999,64})
        foreach (var y in new[] {-1d,0,31.999999999,32,63.999999999,64})
        foreach (var z in new[] {-10d,3.9,4,6.9,7,7.9,8,10})
            Check(new(x,y,z),.1);
        for (var i = 0; i < 4000; i++)
        {
            Vertex p = new(random.NextDouble()*68-2,random.NextDouble()*68-2,random.NextDouble()*24-12);
            var bias = random.NextDouble();
            Check(p,bias);
        }
        grid.Order(threads);
        for (var i = 0; i < 1000; i++)
        {
            Vertex p = new(random.NextDouble()*64,random.NextDouble()*64,random.NextDouble()*20-10);
            Check(p,.1);
        }
    }

    [Fact] public void MaxZEarlyOutIsInclusiveButNeverSkipsAnEarlierOccluder()
    {
        Triangle[] triangles = [
            new(new(0,0,1),new(64,0,1),new(0,64,1),1),
            new(new(32,32,9),new(64,32,9),new(32,64,9),1),
            new(new(0,0,5),new(64,0,5),new(0,64,5),1)];
        var grid = new RasterBuffer(0,0,64,64,64,triangles,4, orderTriangles: true, allowPixelHints: false);
        Assert.True(grid.Visible(new(1,1,4),1)); // Equal max-Z is not an occluder.
        Assert.False(grid.Visible(new(1,1,3.999999),1));
        Assert.False(grid.Visible(new(33,33,5),1)); // Higher triangle added out of order.
        Assert.True(grid.Visible(new(33,33,8),1));
        Assert.True(grid.Visible(new(63,63,0),.1)); // Same bin, outside every triangle.
        Assert.True(grid.Bytes < 64L*64*12); // No retained image buffers.
    }

    [Fact] public void BarycentricToleranceKeepsCoverageOutsideAabbWithinTheOriginalTileOnly()
    {
        foreach (var boundary in new[] {4d,32d})
        {
            var edge = Math.BitDecrement(boundary);
            Triangle triangle = new(new(boundary-1,1,2),new(edge,1,2),new(edge,2,2),1);
            var grid = new RasterBuffer(0,0,64,64,64,[triangle],1, orderTriangles: true, allowPixelHints: false);
            // A 4-pixel bin or strict XY bounds would wrongly accept the first ray.
            // Extending membership across the legacy 32-pixel edge changes the second.
            Assert.Equal(boundary == 32,grid.Visible(new(boundary,1.5,0),.01));
        }
    }

    [Fact] public void NonFiniteDepthsAndSignedZeroDoNotChangeTheSortedTailPredicate()
    {
        Triangle[] triangles = [
            new(new(0,0,double.NaN),new(8,0,2),new(0,8,2),1),
            new(new(0,0,-0d),new(8,0,-0d),new(0,8,-0d),1),
            new(new(0,0,5),new(8,0,5),new(0,8,5),1)];
        var grid = new RasterBuffer(0,0,8,8,64,triangles,4, orderTriangles: true, allowPixelHints: false);
        Assert.False(grid.Visible(new(1,1,4),.1));
        Assert.True(grid.Visible(new(1,1,5),0));
        Assert.True(grid.Visible(new(1,1,0),5));
        Assert.True(grid.Visible(new(1,1,double.NaN),.1));
    }



}
