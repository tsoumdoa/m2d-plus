using System.Reflection;
using M2DPlus.Core.Sections;
using M2DPlus.Rhino.Sections;
using M2DPlus.Rhino.Services;
using Rhino.Geometry;
using Xunit;

namespace M2DPlus.Rhino.Tests;

[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class SectionExceptionFilterTests(RhinoHost host)
{
    private sealed class ThrowingPhaseComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) => StringComparer.Ordinal.Equals(x, y);
        public int GetHashCode(string value) => value == "route C trim" ? throw new FormatException("injected timing failure") : StringComparer.Ordinal.GetHashCode(value);
    }

    [RhinoFact]
    public void RejectedProcessFilterReleasesPhaseMonitor() => host.Run(() =>
    {
        var phases = new PhaseTimings();
        // Throw from the real Add call inside Process's phase lock, without a production fault hook.
        typeof(PhaseTimings).GetField("_seconds", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(phases, new Dictionary<string, double>(new ThrowingPhaseComparer()));
        using var box = Brep.CreateFromBox(new BoundingBox(new Point3d(-1, -1, -1), new Point3d(1, 1, 1)));
        try
        {
            Assert.Throws<FormatException>(() => SectionRegionEngine.ComputeLocal(
                [new("box", box, SectionStyleSnapshot.Default())], new(Plane.WorldXY, .001, .001), null, default, true, null, phases));
            Assert.False(Monitor.IsEntered(phases));
            var other = Task.Run(() =>
            {
                if (!Monitor.TryEnter(phases, TimeSpan.FromSeconds(1))) return false;
                Monitor.Exit(phases); return true;
            });
            Assert.True(other.GetAwaiter().GetResult());
        }
        finally { while (Monitor.IsEntered(phases)) Monitor.Exit(phases); }
    });

}
