using M2DPlus.Core.Experimental;
using M2DPlus.Core.Experimental.IntervalVisibility;
using Xunit;

namespace M2DPlus.Core.Tests;

/// <summary>Whether M2D+ may draw in Rhino's own process, and how much it may count there.</summary>
public sealed class IntervalMemoryTests
{
    private const long G = WorkerMemoryPolicy.GiB, M = 1L << 20;
    // A large building: HLD alone is expected to need 4.4 GiB for its curved faces, which sends it to a worker.
    private static readonly SceneCost Building = new(62 * M, 13_500, 0, 3_300) { CurvedBrepFaces = 5_600, CurvedBrepEdges = 30_000 };
    private static long Preparation(int views) => (Building with { CurvedBrepFaces = 0, CurvedBrepEdges = 0 }).Estimate(views);

    [Fact] public void ALargeBuildingFitsAnOrdinaryPcWhateverHldWouldNeed()
    {
        var ordinary = new MachineMemory(16 * G, 8 * G);
        Assert.False(Building.Admitted(1, NativeScheduler.Global.BudgetBytes));
        Assert.InRange(IntervalMemory.Budget(Building, 1, ordinary), 1.4 * G, 1.6 * G);
        Assert.Equal(IntervalMemory.Budget(Building with { CurvedBrepFaces = 0, CurvedBrepEdges = 0 }, 1, ordinary), IntervalMemory.Budget(Building, 1, ordinary));
    }

    [Fact] public void PreparationComesFirstAndTheEngineCountsAThirdOfTheRest()
    {
        foreach (var free in new[] { 2 * G, 5 * G, 40 * G })
        {
            var memory = new MachineMemory(64 * G, free); var left = InProcessPolicy.Budget(memory) - Preparation(3);
            Assert.Equal(left / 3, IntervalMemory.Budget(Building, 3, memory));
        }
    }

    [Fact] public void AJobThatDoesNotFitIsRefusedWithTheNumbers()
    {
        var error = Assert.Throws<MemoryRefusal>(() => IntervalMemory.Budget(Building, 1, new(16 * G, G / 2)));
        Assert.True(MemoryRefusal.Is(error)); Assert.Contains("needs about 0.5 GiB", error.Message); Assert.Contains("may take 0.3 GiB (0.5 GiB free)", error.Message);
        // The least that is enough, and one step below it.
        var need = Preparation(1) + IntervalMemory.Minimum * IntervalMemory.Growth;
        MachineMemory Free(long budget) => new(64 * G, (long)Math.Ceiling(budget / InProcessPolicy.AvailableFraction) + 1);
        Assert.InRange(IntervalMemory.Budget(Building, 1, Free(need)), IntervalMemory.Minimum, IntervalMemory.Minimum + 1);
        Assert.Throws<MemoryRefusal>(() => IntervalMemory.Budget(Building, 1, Free(need - M)));
    }

    [Fact] public void ASmallDrawingIsTriedHoweverLittleIsFree() =>
        Assert.True(IntervalMemory.Budget(new(M, 500, 0, 50), 4, new(8 * G, 0)) > IntervalMemory.Minimum);

    [Fact] public void InfoSaysWhereAndHowMuch()
    {
        var text = IntervalMemory.Disclosure(new(16 * G, 8 * G));
        Assert.StartsWith("Route: in Rhino's process", text); Assert.Contains("may take 4.8 GiB (8.0 GiB free)", text);
        Assert.Contains("no hard memory cap", text); Assert.DoesNotContain("worker", text);
    }
}
