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
    /// <summary>A given depth ends where it says. An automatic one ends behind everything, whatever its number.</summary>
    [Fact] public void AGivenDepthIsNotAnAutomaticOneOfTheSameLength()
    {
        static EffectiveSettings Get(params string[] lines) => Resolve(lines).Views[0];
        var given = Get("visibility=m2d", "depth=100"); var automatic = Get("visibility=m2d"); Assert.Equal(automatic.Depth, given.Depth);
        Assert.NotEqual(automatic.VisibilityKey(), given.VisibilityKey()); Assert.Equal(given.VisibilityKey(), Get("visibility=m2d", "depth=10 cm").VisibilityKey());
        foreach (var other in new[] { "hld", "pipes", "raster" }) Assert.Equal(Get("visibility=" + other).VisibilityKey(), Get("visibility=" + other, "depth=100").VisibilityKey());
        var options = new JsonSerializerOptions(); options.Converters.Add(new WorkerSettingsConverter());
        Assert.Equal(given.VisibilityKey(), JsonSerializer.Deserialize<EffectiveSettings>(JsonSerializer.Serialize(given, options), options)!.VisibilityKey());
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
        Assert.Equal(.25, IntervalPolicy.FreeCurveError(.1, .1)); Assert.Equal(.25, IntervalPolicy.FreeCurveError(.1, .2));
        Assert.Equal(.44, IntervalPolicy.FreeCurveError(.1, .4), 12);
        foreach (var (drawing, mesh) in new[] { (.5, .1), (.1, .1), (.03, .03), (.001, .01) })
        { Assert.Equal(mesh, IntervalPolicy.MeshTolerance(drawing, 1), 12); Assert.Equal(mesh / 1000, IntervalPolicy.MeshTolerance(drawing / 1000, 1000), 12); }
    }
}
