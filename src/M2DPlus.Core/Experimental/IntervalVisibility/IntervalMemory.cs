namespace M2DPlus.Core.Experimental.IntervalVisibility;

/// <summary>The memory M2D+ may take in Rhino's own process. Nothing enforces it there, so a drawing starts only when it
/// fits beside Rhino and everything else that is open.</summary>
public static class IntervalMemory
{
    /// <summary>The process grows by up to this many times what the engine counts, which is its own tables only.</summary>
    public const int Growth = 3;
    /// <summary>What the engine counts before its first triangle.</summary>
    public const long Minimum = 64L << 20;

    /// <summary>What the engine may count in Rhino's process with this much memory free. Refuses a job that does not fit.</summary>
    public static long Budget(SceneCost scene, int views, MachineMemory memory)
    {
        var preparation = scene.PreparationEstimate(views); var budget = InProcessPolicy.Budget(memory);
        var engine = (budget - preparation) / Growth;
        return engine >= Minimum ? engine : throw new MemoryRefusal(FormattableString.Invariant(
            $"{IntervalPolicy.Label} needs about {GiB(preparation + Minimum * Growth):F1} GiB for this model and may take {GiB(budget):F1} GiB ({GiB(memory.AvailableBytes):F1} GiB free)"));
    }

    /// <summary>The Info line of a view drawn in Rhino's process.</summary>
    public static string Disclosure(MachineMemory memory) => FormattableString.Invariant(
        $"Route: in Rhino's process, one view after another; may take {GiB(InProcessPolicy.Budget(memory)):F1} GiB ({GiB(memory.AvailableBytes):F1} GiB free); no hard memory cap; a native call may finish after Cancel.");

    private static double GiB(long bytes) => bytes / (double)WorkerMemoryPolicy.GiB;
}
