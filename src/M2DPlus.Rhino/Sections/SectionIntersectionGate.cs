using M2DPlus.Rhino.Services;

namespace M2DPlus.Rhino.Sections;

/// <summary>Reentrant native-call serialization with bounded waiting. Never replace a poisoned gate:
/// its previous owner may still be using native geometry.</summary>
internal sealed class SectionIntersectionGate
{
    private readonly object _sync = new();
    private readonly TimeSpan _timeout;
    private readonly bool _worker;
    private string? _failure;
    // Access only while holding _sync. Retain the last owner at depth zero: acquiring
    // on a different thread proves this is ownership transfer, not a leaked reentrant enter.
    private Thread? _owner;
    private int _depth;

    internal SectionIntersectionGate(TimeSpan? timeout = null, bool? worker = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        _worker = worker ?? HostPlatform.IsDrawingWorker;
    }
    internal bool IsEntered => Monitor.IsEntered(_sync);
    internal string? Failure => Volatile.Read(ref _failure);

    internal Scope Enter()
    {
        if (_worker) ThrowIfFailed();
        // Keep acquisition in its own method, without a ref-bool lockTaken local. A Release compiler
        // can reuse that local for a surrounding pattern filter before the lock's finally unwinds.
        if (!Monitor.TryEnter(_sync, Failure is null ? _timeout : TimeSpan.Zero))
        {
            Interlocked.CompareExchange(ref _failure,
                $"Section work stopped: the section intersection gate stayed busy for {_timeout.TotalSeconds:g} s. Restart Rhino if this repeats.", null);
            ThrowIfFailed();
        }
        if (Failure is not null)
        {
            if (!_worker && _depth == 0 && !ReferenceEquals(_owner, Thread.CurrentThread))
                Interlocked.Exchange(ref _failure, null);
            else
            {
                Monitor.Exit(_sync);
                ThrowIfFailed();
            }
        }
        _owner = Thread.CurrentThread;
        _depth++;
        return new(this);
    }

    internal void ThrowIfFailed()
    {
        if (Failure is { } failure) throw new SectionIntersectionGateException(failure);
    }

    private void Exit()
    {
        _depth--;
        Monitor.Exit(_sync);
    }

    internal readonly struct Scope(SectionIntersectionGate gate) : IDisposable
    {
        public void Dispose() => gate.Exit();
    }
}

internal sealed class SectionIntersectionGateException : Exception
{
    internal SectionIntersectionGateException(string message) : base(message) => ReuseScope.Failed();
}
