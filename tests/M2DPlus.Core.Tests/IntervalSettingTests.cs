using System.Text.Json;
using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Core.Experimental.RasterVisibility;
using Xunit;

namespace M2DPlus.Core.Tests;

public sealed class IntervalSettingTests
{
    private static SettingsResolution Resolve(params string[] lines) => Settings.Resolve(
        [new("v", "Top", ViewSourceKind.Direction, false, 100, .001)], [lines], DocumentUnits.Millimetres);

    [Fact] public void TheEngineIsOptInAndKeysOnlyItsOwnDrawings()
    {
        var own = Resolve("visibility=M2D").Views[0];
        Assert.Equal(VisibilityMode.Interval, own.Visibility); Assert.Equal(VisibilityMode.Hld, Resolve().Views[0].Visibility);
        Assert.StartsWith("hld-threaded-v4;" + IntervalPolicy.Identity + ";", own.VisibilityKey());
        Assert.EndsWith(";visibility=m2d", own.VisibilityKey());
        Assert.Contains("visibility = m2d (set by input)", own.Describe());
        foreach (var other in new[] { "hld", "pipes", "raster" })
            Assert.DoesNotContain("interval", Resolve("visibility=" + other).Views[0].VisibilityKey());
        var options = new JsonSerializerOptions(); options.Converters.Add(new WorkerSettingsConverter());
        var restored = JsonSerializer.Deserialize<EffectiveSettings>(JsonSerializer.Serialize(own, options), options)!;
        Assert.Equal(own.VisibilityKey(), restored.VisibilityKey());
        Assert.Contains(Resolve("visibility=interval").Diagnostics, d => d.Key == "visibility"); // The member name is not a setting.
    }
    [Fact] public void RunTextNamesEveryEngineThatAPerViewRowUses()
    {
        const string Own = "\n# " + IntervalPolicy.Identity;
        Assert.EndsWith("visibility=m2d" + Own, Settings.RunText(["visibility=m2d"]));
        Assert.EndsWith(Own, Settings.RunText(new SettingsRow([KeyValuePair.Create("visibility", "m2d")])));
        Assert.DoesNotContain("#", Settings.RunText(["visibility=m2d", "visibility=hld"]));
        Assert.EndsWith("\n# " + RasterPolicy.Identity + Own, Settings.RunText(["[Top]", "visibility=m2d", "[Front]", "visibility=raster"]));
    }
    [Fact] public void CurvedFacesAreMeshedToATenthOfAMillimetreInAnyUnitAndOnlyCoarserWhenNeeded()
    {
        Assert.Equal(.1, IntervalPolicy.MeshTolerance(.1, 1)); Assert.Equal(.1, IntervalPolicy.MeshTolerance(5, 1));
        Assert.Equal(.0001, IntervalPolicy.MeshTolerance(.001, 1000), 12); Assert.Equal(.01, IntervalPolicy.MeshTolerance(.01, 1));
        Assert.Equal(.8, IntervalPolicy.CoarserMeshTolerance(.1, 1), 12);
        Assert.Equal(.1, IntervalPolicy.CoarserMeshTolerance(.001, 1), 12); // A very fine document tolerance first gives way to 0.1 mm.
        Assert.True(IntervalPolicy.MeshBytes(1000) > RasterPolicy.MeshBytes(1000));
    }
}
