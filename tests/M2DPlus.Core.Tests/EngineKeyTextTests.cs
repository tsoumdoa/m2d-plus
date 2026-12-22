using Xunit;

namespace M2DPlus.Core.Tests;

/// <summary>The exact key texts of the engines that existed before M2D+. A change here throws away stored drawings and
/// redraws every document, so adding an engine must leave them alone.</summary>
public sealed class EngineKeyTextTests
{
    private const string Raster = "raster-ray-triangles-v3/pixel8192-mesh32-double/bias2tol+mesh/no-face-shortcut";
    private static string Key(params string[] lines) => Settings.Resolve(
        [new("v", "Top", ViewSourceKind.Direction, false, 100, .001)], [lines], DocumentUnits.Millimetres).Views[0].VisibilityKey();

    [Theory]
    [InlineData("hidden=on", "hld-threaded-v4;depth=100;farclip=noline;crop=off;hidden=on;tangents=off;seams=off;glass=opaque;tolerance=0.1;cutonly=off")]
    [InlineData("visibility=hld", "hld-threaded-v4;depth=100;farclip=noline;crop=off;hidden=on;tangents=off;seams=off;glass=opaque;tolerance=0.1;cutonly=off")]
    [InlineData("visibility=pipes", "hld-threaded-v4;depth=100;farclip=noline;crop=off;hidden=on;tangents=off;seams=off;glass=opaque;tolerance=0.1;cutonly=off;visibility=pipes")]
    [InlineData("visibility=raster", "hld-threaded-v4;" + Raster + ";depth=100;farclip=noline;crop=off;hidden=on;tangents=off;seams=off;glass=opaque;tolerance=0.1;cutonly=off;visibility=raster")]
    public void VisibilityKeysAreUnchanged(string line, string expected) => Assert.Equal(expected, Key(line));

    [Theory]
    [InlineData("scale=1:50", "")]
    [InlineData("visibility=hld", "")]
    [InlineData("visibility=pipes", "")]
    [InlineData("visibility=raster", "\n# " + Raster)]
    [InlineData("visibility=raster\nvisibility=pipes", "")]
    [InlineData("visibility=raster\nvisibility=nonsense", "\n# " + Raster)]
    [InlineData("[Top]\nvisibility=raster\n[Front]\nvisibility=hld", "\n# " + Raster)]
    [InlineData("[Top]\nvisibility=raster\n[Front]\nvisibility=raster", "\n# " + Raster)]
    public void RunTextIsUnchanged(string text, string added)
    {
        Assert.Equal(text + added, Settings.RunText([text]));
        if (!text.Contains('\n'))
            Assert.Equal(text + added, Settings.RunText(new SettingsRow([KeyValuePair.Create(text.Split('=')[0], text.Split('=')[1])])));
    }
}
