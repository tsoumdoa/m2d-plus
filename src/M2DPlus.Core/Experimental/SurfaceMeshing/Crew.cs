using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>Threads that share a list of work.</summary>
/// <typeparam name="T">What one thread reuses from one piece of work to the next.</typeparam>
internal sealed class Crew<T>(Func<T> make, ParallelOptions options) where T : class
{
    private readonly ConcurrentBag<T> _tools = [];

    /// <summary>Hands out the work one piece at a time, in order.</summary>
    internal void Run(int count, Action<T, int> action)
    {
        var threads = Math.Min(count, options.MaxDegreeOfParallelism > 0 ? options.MaxDegreeOfParallelism : Environment.ProcessorCount);
        options.CancellationToken.ThrowIfCancellationRequested();
        if (threads == 0) return;
        var next = -1;
        try
        {
            Parallel.For(0, threads, options, (_, loop) =>
            {
                if (!_tools.TryTake(out var tools)) tools = make();
                for (int i; !loop.ShouldExitCurrentIteration && (i = Interlocked.Increment(ref next)) < count;)
                {
                    options.CancellationToken.ThrowIfCancellationRequested();
                    action(tools, i);
                }
                _tools.Add(tools);
            });
        }
        catch (AggregateException e)
        {
            // What a caller's own code threw should reach the caller as it was.
            ExceptionDispatchInfo.Throw(e.Flatten().InnerExceptions[0]);
        }
    }
}
