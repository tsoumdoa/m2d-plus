namespace M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>
/// Counts the work of one body after another, in units of very roughly ten nanoseconds. It ends a body that takes too long, and notices
/// that the caller has cancelled. What is counted does not depend on the computer or the threads, so the same bodies are refused
/// everywhere. Work that belongs to no body only ends when the caller cancels. For one thread; the sum is kept in the body.
/// </summary>
internal sealed class Effort(CancellationToken token)
{
    /// <summary>Less than a second on one thread. The largest body of two real buildings needs 0.8 million at 0.1 mm and 9 million at 0.01 mm.</summary>
    internal const long Most = 40_000_000;

    /// <summary>What looking at one place costs.</summary>
    internal const int Curve = 4, Surface = 12;

    private BodyWork? _body;
    private long _new;

    internal void Begin(BodyWork body) { _body = body; _new = 50; }

    /// <summary>For the few places that are looked at after a body is done.</summary>
    internal static Effort Uncounted() => new(default);

    internal void Spend(long units)
    {
        if ((_new += units) < 20_000) return;
        token.ThrowIfCancellationRequested();
        End();
        if (_body?.Effort > Most) throw new BadGeometry(TooMuch);
    }

    internal const string TooMuch = "a body needs too much work";

    /// <summary>Adds what was done since the last time.</summary>
    internal void End() { if (_body is not null) Interlocked.Add(ref _body.Effort, _new); _new = 0; }
}
