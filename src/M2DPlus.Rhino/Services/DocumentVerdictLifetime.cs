using M2DPlus.Rhino.Sections;

namespace M2DPlus.Rhino.Services;

/// <summary>One document-close invalidation handler. Weak registrations never root caches or pools.
/// Only completed verdicts for the closing source serial are removed; scene/geometry caches stay intact.</summary>
internal static class DocumentVerdictLifetime
{
    private static readonly object Sync = new();
    private static readonly List<WeakReference<CompletedSectionVerdicts>> Stores = [];
    private static readonly List<WeakReference<DrawingWorkerPool>> Pools = [];
    private static bool _subscribed;
    internal static void Register(CompletedSectionVerdicts store)
    {
        lock (Sync)
        {
            Stores.RemoveAll(r => !r.TryGetTarget(out _));
            Stores.Add(new(store));
            if (!_subscribed) { global::Rhino.RhinoDoc.CloseDocument += Closed; _subscribed = true; }
        }
    }
    internal static void Register(DrawingWorkerPool pool)
    { lock (Sync) { Pools.RemoveAll(r => !r.TryGetTarget(out _)); Pools.Add(new(pool)); } }
    private static void Closed(object? sender, global::Rhino.DocumentEventArgs e) => Forget(e.Document.RuntimeSerialNumber);
    // Also used by the host-thread headless verification fallback. The operation is idempotent.
    internal static void Forget(uint serial)
    {
        CompletedSectionVerdicts[] stores;
        DrawingWorkerPool[] pools;
        lock (Sync)
        {
            Stores.RemoveAll(r => !r.TryGetTarget(out _)); Pools.RemoveAll(r => !r.TryGetTarget(out _));
            stores = Stores.Select(r => r.TryGetTarget(out var s) ? s : null).OfType<CompletedSectionVerdicts>().ToArray();
            pools = Pools.Select(r => r.TryGetTarget(out var p) ? p : null).OfType<DrawingWorkerPool>().ToArray();
        }
        var known = false;
        foreach (var store in stores) known |= store.ForgetDocument(serial);
        // Unrelated headless/self-test documents never touched a store and cause no worker traffic.
        if (known) foreach (var pool in pools) pool.ForgetDocumentInBackground(serial);
    }
}
