namespace M2DPlus.Core.Experimental;

/// <summary>An experimental engine declines work that does not fit its memory budget. Less detail may still fit.</summary>
public class MemoryRefusal(string message) : NotSupportedException(message)
{
    /// <summary>True also when every failure of a parallel loop is one.</summary>
    public static bool Is(Exception error) => error is MemoryRefusal ||
        error is AggregateException many && many.Flatten().InnerExceptions is { Count: > 0 } inner && inner.All(e => e is MemoryRefusal);
}
