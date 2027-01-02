using CompletedVerdict = M2DPlus.Rhino.Sections.SectionVerdictCache.CompletedVerdict;

namespace M2DPlus.Rhino.Sections;

/// <summary>
/// Completed canonical verdicts only. Owns immutable managed values, never pending work, closures or Rhino geometry.
/// Each SceneCache or worker server owns one store. Computation happens outside this lock. Clear epochs reject
/// inserts and lookups from already captured scenes, including work still running when Clear occurred.
/// </summary>
internal sealed class CompletedSectionVerdicts
{
    // The same owner and retirement boundary as cross-revision section results. A drawing still running keeps the
    // store it began with, and what it puts there goes with it.
    private Experimental.IntervalVisibility.KeptDrawings? _drawings;
    internal Experimental.IntervalVisibility.KeptDrawings? KeptDrawings(uint document, long epoch)
    {
        lock (_sync) return epoch == _epoch && Admits(document) ? _drawings ??= new() : null;
    }
    internal void ForgetDrawings(long epoch)
    {
        lock (_sync) if (_epoch == epoch) _drawings = null;
    }
    internal void ForgetDrawings(Guid component) { lock (_sync) _drawings?.Forget(component); }
    internal const long DefaultMaximumBytes = 8L * 1024 * 1024;
    internal const int DefaultMaximumEntries = 8192;
    // Closed serials must not be resurrected by a late scene/reply. At capacity, new documents simply do not cache.
    // Separate bounded bookkeeping: <=8192 uint/bool dictionary slots, conservatively <=1 MiB.
    internal const int MaximumDocuments = 8192;
    private sealed record Entry(string Key, CompletedVerdict Value, long Bytes, uint Document);
    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _age = new();
    private readonly Dictionary<uint, bool> _documents = new();
    private readonly bool _observeDocumentClose;
    private bool _registered;
    private readonly long _maximumBytes;
    private readonly int _maximumEntries;
    private long _bytes, _epoch, _hits;
    internal CompletedSectionVerdicts(long maximumBytes = DefaultMaximumBytes, int maximumEntries = DefaultMaximumEntries,
        bool observeDocumentClose = false)
    {
        if (maximumBytes < 0 || maximumEntries < 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        _maximumBytes = maximumBytes; _maximumEntries = maximumEntries;
        _observeDocumentClose = observeDocumentClose;
    }
    internal void RegisterDocument(uint serial)
    {
        if (serial == 0) return; // Synthetic/unscoped scenes have no live document lifetime.
        var register = false;
        lock (_sync)
        {
            if (!_documents.ContainsKey(serial) && _documents.Count < MaximumDocuments) _documents.Add(serial, false);
            if (_observeDocumentClose && !_registered) { _registered = true; register = true; }
        }
        if (register) Services.DocumentVerdictLifetime.Register(this);
    }
    internal bool IsDocumentClosed(uint serial)
    { lock (_sync) return serial != 0 && _documents.TryGetValue(serial, out var closed) && closed; }
    private bool Admits(uint serial) => serial == 0 || _documents.TryGetValue(serial, out var closed) && !closed;
    internal bool ForgetDocument(uint serial)
    {
        lock (_sync)
        {
            if (serial == 0 || !_documents.TryGetValue(serial, out var closed) || closed) return false;
            _documents[serial] = true;
            _drawings = null;
            for (var node = _age.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.Document == serial)
                { _age.Remove(node); _entries.Remove(node.Value.Key); _bytes -= node.Value.Bytes; }
                node = next;
            }
            return true;
        }
    }
    internal long Epoch { get { lock (_sync) return _epoch; } }
    internal long RetainedBytes { get { lock (_sync) return _bytes; } }
    internal long Hits { get { lock (_sync) return _hits; } }
    internal int Count { get { lock (_sync) return _entries.Count; } }
    internal bool TryGet(string key, long epoch, out CompletedVerdict value, uint document = 0)
    {
        lock (_sync)
        {
            if (epoch == _epoch && Admits(document) && _entries.TryGetValue(key, out var node) && node.Value.Document == document)
            {
                _age.Remove(node); _age.AddLast(node); _hits++; value = node.Value.Value; return true;
            }
            value = null!; return false;
        }
    }
    internal void Remember(string key, CompletedVerdict value, long epoch, uint document = 0)
    {
        if (!value.Reusable) return;
        // Conservative managed accounting: UTF-16 strings plus record, node, dictionary slots and object headers.
        var bytes = 256L + 2L * (key.Length + value.Message.Length);
        lock (_sync)
        {
            if (epoch != _epoch || !Admits(document) || bytes > _maximumBytes || _maximumEntries == 0 || _entries.ContainsKey(key)) return;
            while (_entries.Count >= _maximumEntries || _bytes > _maximumBytes - bytes)
            {
                var oldest = _age.First!; _age.RemoveFirst(); _entries.Remove(oldest.Value.Key); _bytes -= oldest.Value.Bytes;
            }
            var added = new LinkedListNode<Entry>(new Entry(key, value, bytes, document));
            _entries.Add(key, added); // A dictionary allocation failure must not leave an unaccounted LRU node.
            _age.AddLast(added); _bytes += bytes;
        }
    }
    internal void Clear()
    {
        // Keep bounded document retirement markers: a still-leased closed document cannot refill after Clear.
        lock (_sync) { _drawings = null; _epoch++; _entries.Clear(); _age.Clear(); _bytes = 0; }
    }
}
