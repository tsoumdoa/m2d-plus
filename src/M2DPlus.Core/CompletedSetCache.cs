namespace M2DPlus.Core;

/// <summary>Process-wide accounting target. Latest completed sets are pinned, matching the previous
/// whole-batch cache contract. Retirement and lease disposal always happen outside Sync.</summary>
public sealed class CompletedSetBudget<T> where T : class, IDisposable
{
    internal readonly object Sync = new();
    public long LimitBytes { get; }
    private long _retained, _retired, _pending;
    public long RetainedBytes { get { lock (Sync) return _retained; } }
    public long RetiredLeasedBytes { get { lock (Sync) return _retired; } }
    public long PendingBytes { get { lock (Sync) return _pending; } }
    public CompletedSetBudget(long limitBytes) => LimitBytes = limitBytes > 0 ? limitBytes : throw new ArgumentOutOfRangeException(nameof(limitBytes));

    internal sealed class Value(CompletedSetBudget<T> budget, T data, long bytes) : IDisposable
    {
        private T? _data = data;
        internal T Data => _data ?? throw new ObjectDisposedException(nameof(Value));
        internal bool Owned { get; private set; }
        internal void TakeOwnership() { Owned = true; budget._pending += bytes; }
        public void Dispose()
        {
            var release = Interlocked.Exchange(ref _data, null);
            if (!Owned) return;
            try { release?.Dispose(); }
            finally { lock (budget.Sync) budget._retired -= bytes; }
        }
    }
    internal sealed class Entry
    {
        internal readonly string Key;
        internal readonly string? FallbackKey;
        internal readonly long Bytes;
        internal readonly Value Tracked;
        internal readonly LeaseEntry<Value> Owner;
        internal bool Retained, Retired;
        internal Entry(CompletedSetBudget<T> budget, string key, string? fallbackKey, T data, long bytes)
        { Key = key; FallbackKey = fallbackKey; Bytes = bytes; Tracked = new(budget, data, bytes); Owner = new(Tracked); }
    }
    internal void Retire(Entry entry, List<IDisposable> releases)
    {
        if (entry.Retired) return;
        entry.Retired = true;
        if (entry.Retained) { entry.Retained = false; _retained -= entry.Bytes; }
        else if (entry.Tracked.Owned) _pending -= entry.Bytes;
        if (entry.Tracked.Owned) _retired += entry.Bytes;
        releases.Add(entry.Owner);
    }
    internal void Retain(Entry entry)
    {
        if (entry.Retained || entry.Retired) return;
        entry.Retained = true; _pending -= entry.Bytes; _retained += entry.Bytes;
    }
    /// <summary>V1 has no older history: every retained entry belongs to a pinned latest set.
    /// There is nothing evictable. Read fresh RAM/commit afterwards; never credit this as release.</summary>
    public void EvictAll() { }
    internal static void Release(IEnumerable<IDisposable> releases)
    {
        List<Exception>? errors = null;
        foreach (var release in releases)
            try { release.Dispose(); } catch (Exception error) { (errors ??= []).Add(error); }
        if (errors is not null) throw new AggregateException(errors);
    }
}

/// <summary>Only the latest completed set, pinned without a byte or entry cap. A transaction borrows hits and
/// owns fresh misses until whole-set presentation. Clear epochs prevent in-flight repopulation.</summary>
public sealed class CompletedSetCache<T>(CompletedSetBudget<T> budget) : IDisposable where T : class, IDisposable
{
    private readonly CompletedSetBudget<T> _budget = budget ?? throw new ArgumentNullException(nameof(budget));
    private Dictionary<string, CompletedSetBudget<T>.Entry> _previous = new(StringComparer.Ordinal);
    private Dictionary<string, object> _presentation = new(StringComparer.Ordinal);
    private long _epoch;
    private bool _disposed;
    public long Epoch { get { lock (_budget.Sync) return _epoch; } }
    private void RetirePrevious(List<IDisposable> releases)
    {
        _epoch++;
        foreach (var entry in _previous.Values) _budget.Retire(entry, releases);
        _previous.Clear();
        _presentation.Clear();
    }
    public void Clear()
    {
        List<IDisposable> releases = [];
        lock (_budget.Sync) RetirePrevious(releases);
        CompletedSetBudget<T>.Release(releases);
    }
    public void Dispose()
    {
        List<IDisposable> releases = [];
        lock (_budget.Sync) { _disposed = true; RetirePrevious(releases); }
        CompletedSetBudget<T>.Release(releases);
    }
    /// <summary>Fallback keys may borrow the same previous owner under a new full key. The caller must refresh
    /// full-key-dependent presentation. Immutable presentation state is retained beside the current full key.</summary>
    public Transaction Begin(IReadOnlyList<string> keys, long epoch, IReadOnlyList<string>? fallbackKeys = null)
    {
        if (fallbackKeys is not null && fallbackKeys.Count != keys.Count) throw new ArgumentException("Fallback keys must align with slots.", nameof(fallbackKeys));
        var transaction = new Transaction(this, keys.ToArray(), epoch, fallbackKeys?.ToArray());
        try
        {
            lock (_budget.Sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var fallbacks = fallbackKeys is null ? null : _previous.Values.Where(e => !e.Retired && e.FallbackKey is not null)
                    .GroupBy(e => e.FallbackKey!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                for (var i = 0; i < keys.Count; i++)
                    if (_epoch == epoch)
                    {
                        if (_previous.TryGetValue(keys[i], out var entry) && !entry.Retired) transaction.Borrow(i, entry);
                        else if (fallbackKeys is not null && fallbacks!.TryGetValue(fallbackKeys[i], out entry)) transaction.Borrow(i, entry);
                    }
            }
            return transaction;
        }
        catch { transaction.Dispose(); throw; }
    }
    public sealed class Transaction : IDisposable
    {
        private readonly CompletedSetCache<T> _cache;
        private readonly string[] _keys;
        private readonly string[]? _fallbackKeys;
        private readonly long _epoch;
        private readonly CompletedSetBudget<T>.Entry?[] _entries;
        private readonly LeaseEntry<CompletedSetBudget<T>.Value>.Lease?[] _leases;
        private readonly bool[] _hits;
        private readonly object?[] _presentation;
        private bool _disposed;
        internal Transaction(CompletedSetCache<T> cache, string[] keys, long epoch, string[]? fallbackKeys)
        { _cache = cache; _keys = keys; _fallbackKeys = fallbackKeys; _epoch = epoch; _entries = new CompletedSetBudget<T>.Entry?[keys.Length]; _leases = new LeaseEntry<CompletedSetBudget<T>.Value>.Lease?[keys.Length]; _hits = new bool[keys.Length]; _presentation = new object?[keys.Length]; }
        internal void Borrow(int slot, CompletedSetBudget<T>.Entry entry)
        {
            _leases[slot] = entry.Owner.Acquire(); _entries[slot] = entry; _hits[slot] = true;
            if (_cache._previous.TryGetValue(_keys[slot], out var exact) && ReferenceEquals(exact, entry))
                _presentation[slot] = _cache._presentation.GetValueOrDefault(_keys[slot]);
        }
        public bool IsHit(int slot) => _hits[slot];
        /// <summary>The retained realization was made under a different full key, even after a fallback was committed.</summary>
        public bool IsFallbackHit(int slot) => _hits[slot] && _entries[slot]!.Key != _keys[slot];
        public object? PresentationState(int slot) => _presentation[slot];
        public void SetPresentationState(int slot, object state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _presentation[slot] = state ?? throw new ArgumentNullException(nameof(state));
        }
        public T this[int slot] => _leases[slot]?.Value.Data ?? throw new InvalidOperationException("Missing drawing slot.");
        /// <summary>Atomic ownership transfer for all misses. The caller owns every value if staging fails.</summary>
        public void Adopt(IReadOnlyList<int> slots, IReadOnlyList<T> values, IReadOnlyList<long> bytes)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (slots.Count != values.Count || slots.Count != bytes.Count || slots.Distinct().Count() != slots.Count ||
                slots.Any(s => s < 0 || s >= _entries.Length || _entries[s] is not null) || values.Any(v => v is null) || bytes.Any(b => b < 0))
                throw new ArgumentException("Invalid miss ownership transfer.");
            var staged = new CompletedSetBudget<T>.Entry?[slots.Count];
            var leases = new LeaseEntry<CompletedSetBudget<T>.Value>.Lease?[slots.Count];
            try
            {
                for (var i = 0; i < slots.Count; i++)
                { staged[i] = new(_cache._budget, _keys[slots[i]], _fallbackKeys?[slots[i]], values[i], bytes[i]); leases[i] = staged[i]!.Owner.Acquire(); }
            }
            catch
            {
                CompletedSetBudget<T>.Release(leases.OfType<IDisposable>().Concat(staged.OfType<CompletedSetBudget<T>.Entry>().Select(e => e.Owner)));
                throw;
            }
            lock (_cache._budget.Sync)
                for (var i = 0; i < slots.Count; i++)
                { staged[i]!.Tracked.TakeOwnership(); _entries[slots[i]] = staged[i]; _leases[slots[i]] = leases[i]; }
        }
        /// <summary>Only current, fully presented requests replace the latest set. Non-reusable slots are omitted;
        /// successful siblings remain pinned. Duplicate keys retain one owner.</summary>
        public bool Commit(Func<T, bool> reusable, CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            List<IDisposable> releases = [];
            lock (_cache._budget.Sync)
            {
                token.ThrowIfCancellationRequested();
                if (_cache._disposed || _cache._epoch != _epoch) return false;
                if (_entries.Any(e => e is null)) throw new InvalidOperationException("Incomplete drawing set.");
                var next = new Dictionary<string, CompletedSetBudget<T>.Entry>(StringComparer.Ordinal);
                var presentation = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var slot in Enumerable.Range(0, _entries.Length))
                {
                    var entry = _entries[slot]!;
                    if (!entry.Retired && reusable(this[slot]) && next.TryAdd(_keys[slot], entry) && _presentation[slot] is { } state)
                        presentation.Add(_keys[slot], state);
                }
                foreach (var old in _cache._previous.Values)
                    if (!next.Values.Contains(old)) _cache._budget.Retire(old, releases);
                foreach (var entry in next.Values) _cache._budget.Retain(entry);
                _cache._previous = next;
                _cache._presentation = presentation;
            }
            CompletedSetBudget<T>.Release(releases);
            return true;
        }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            List<IDisposable> releases = [];
            lock (_cache._budget.Sync)
            {
                foreach (var entry in _entries.OfType<CompletedSetBudget<T>.Entry>().Distinct())
                    if (!entry.Retained) _cache._budget.Retire(entry, releases);
                releases.AddRange(_leases.OfType<IDisposable>());
            }
            CompletedSetBudget<T>.Release(releases);
        }
    }
}
