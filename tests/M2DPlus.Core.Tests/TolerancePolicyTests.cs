using System.Text.Json;
using Xunit;

namespace M2DPlus.Core.Tests;

public sealed class TolerancePolicyTests
{
    [Theory]
    [InlineData(DocumentUnits.Millimetres, .001, .1)]
    [InlineData(DocumentUnits.Millimetres, .1, .1)]
    [InlineData(DocumentUnits.Millimetres, .5, .5)]
    [InlineData(DocumentUnits.Metres, .000001, .0001)]
    [InlineData(DocumentUnits.Metres, .001, .001)]
    [InlineData(DocumentUnits.Centimetres, .0001, .01)]
    [InlineData(DocumentUnits.Kilometres, .000000001, .0000001)]
    [InlineData(DocumentUnits.Inches, .00001, .003937007874015748)]
    [InlineData(DocumentUnits.Feet, .00001, .0003280839895013123)]
    public void DefaultIsPhysicalPointOneMillimetresButNeverFinerThanDocument(DocumentUnits units, double document, double expected)
    {
        var view = new ViewSettingsContext("v", "V", ViewSourceKind.Direction, false, 10000, document);
        var result = Settings.Resolve([view], [], units);
        Assert.Empty(result.Diagnostics);
        var effective = result.Views[0];
        Assert.Equal(expected, effective.Tolerance, 12);
        Assert.Equal(document, view.DocumentTolerance);
        Assert.Equal("default", effective["tolerance"].Text);
        if (document < expected)
            Assert.Equal(effective.VisibilityKey(), Settings.Resolve([view], [["tolerance=.1 mm"]], units).Views[0].VisibilityKey());
        var copy = Settings.CopyAsText(result.Views);
        Assert.Contains("tolerance = default", copy);
        Assert.Equal(effective.VisibilityKey(), Settings.Resolve([view], [[copy]], units).Views[0].VisibilityKey());
        var options = new JsonSerializerOptions(); options.Converters.Add(new WorkerSettingsConverter());
        var restored = JsonSerializer.Deserialize<EffectiveSettings>(JsonSerializer.Serialize(effective, options), options)!;
        Assert.Equal(effective["tolerance"], restored["tolerance"]);
        Assert.Equal(effective.VisibilityKey(), restored.VisibilityKey());
    }

    [Fact]
    public void DefaultAndDocumentKeysDifferOnlyWhenTheirEffectiveDistancesDiffer()
    {
        var view = new ViewSettingsContext("v", "V", ViewSourceKind.Direction, false, 10000, .001);
        EffectiveSettings Resolve(string text, double document) =>
            Settings.Resolve([view with { DocumentTolerance = document }], [[text]], DocumentUnits.Millimetres).Views[0];
        Assert.NotEqual(Resolve("", .001).VisibilityKey(), Resolve("tolerance=document", .001).VisibilityKey());
        Assert.Equal(Resolve("", .001).VisibilityKey(), Resolve("tolerance=.1 mm", .001).VisibilityKey());
        Assert.Equal(Resolve("", .5).VisibilityKey(), Resolve("tolerance=auto", .5).VisibilityKey());
        Assert.Equal(.001, Resolve("tolerance=document", .001).Tolerance);
        Assert.Equal(.002, Resolve("tolerance=document", .002).Tolerance);
        Assert.Equal(.0001, Resolve("tolerance=.0001 mm", .5).Tolerance);
        var copied = Settings.CopyAsText([Resolve("", .001)]);
        Assert.Equal(.5, Resolve(copied, .5).Tolerance);
    }

    [Theory]
    [InlineData(1, true)] [InlineData(5, true)] [InlineData(10, false)]
    [InlineData(20, false)] [InlineData(50, false)] [InlineData(100, false)]
    public void DefaultKeepsIntendedAdvisoryScaleWarnings(double scale, bool warns)
    {
        var view = new ViewSettingsContext("v", "V", ViewSourceKind.Direction, false, 10000, .001);
        var result = Settings.Resolve([view], [[$"scale={scale}"]], DocumentUnits.Millimetres);
        Assert.Equal(warns, result.Diagnostics.Any(d => d.Key == "tolerance" && d.Severity == DiagnosticSeverity.Warning));
    }

    [Theory]
    [InlineData(1,.01)] [InlineData(5,.01)] [InlineData(10,.1)] [InlineData(20,.1)]
    [InlineData(49,.1)] [InlineData(50,1)] [InlineData(100,1)]
    public void ScaleAdviceUsesPhysicalMillimetres(double scale,double limit)
    {
        Assert.Null(TolerancePolicy.ScaleWarning(limit,scale,DocumentUnits.Millimetres));
        Assert.NotNull(TolerancePolicy.ScaleWarning(limit*1.01,scale,DocumentUnits.Millimetres));
        Assert.Null(TolerancePolicy.ScaleWarning(limit*.001,scale,DocumentUnits.Metres));
        Assert.NotNull(TolerancePolicy.ScaleWarning(limit*.00101,scale,DocumentUnits.Metres));
    }

    [Fact]
    public void OverrideControlsAdviceWithoutChangingDocumentTolerance()
    {
        var view=new ViewSettingsContext("a","Detail",ViewSourceKind.Direction,false,10,.1);
        var document=Settings.Resolve([view],[["scale=1:5"]],DocumentUnits.Millimetres);
        Assert.Contains(document.Diagnostics,d => d.Key=="tolerance" && d.Severity==DiagnosticSeverity.Warning);
        Assert.Equal(.1,document.Views[0].Tolerance);
        var overridden=Settings.Resolve([view],[["scale=1:5","tolerance=.001 mm"]],DocumentUnits.Millimetres);
        Assert.DoesNotContain(overridden.Diagnostics,d => d.Key=="tolerance");
        Assert.Equal(.001,overridden.Views[0].Tolerance);
        Assert.Equal(.1,view.DocumentTolerance);
    }
}
